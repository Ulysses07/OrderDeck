using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Data.Migrations;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Data;

/// <summary>
/// CustomerProjectionUniqueIdentity göçü (B1 — kişi başına tek asıl kayıt)
/// gerçek SQL Server'da, DOLU bir tabloya karşı: hedeften bir önceki göçe
/// kadar kur → eski şemaya satır yaz → yalnız hedefi uygula
/// (<see cref="CustomerProjectionFullSyncMigrationTests"/> deseni).
///
/// <para>Göçün tek kapısı var ve prod açılışını durdurabilen tek şey o: kopyalı
/// asıl kayıt (birleştirme koşmamış). OKUNUR bir mesajla düşmeli ve HİÇBİR şeyi
/// değiştirmemeli — göç kayda geçmez, eski indeks yerinde kalır, deploy'un
/// otomatik geri alması önceki imaja temiz döner. Onarılmamış (NEWID) anahtar
/// kapı DEĞİL: indeksi engellemez, açılıştaki onarım işi düzeltir.</para>
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class CustomerProjectionUniqueIdentityMigrationTests
{
    private const string OldIndex = "IX_WpfCustomerProjections_LicenseId_Platform_IdentityKey";

    private readonly SqlServerContainerFixture _sql;

    public CustomerProjectionUniqueIdentityMigrationTests(SqlServerContainerFixture sql) => _sql = sql;

    /// <summary>B1'den bir önceki göçe kadar kurulmuş veritabanı ve bir lisans.</summary>
    private sealed class PreviousSchema : IAsyncDisposable
    {
        public required string ConnectionString { get; init; }
        public required LicenseDbContext Db { get; init; }
        public required IMigrator Migrator { get; init; }
        public required string Target { get; init; }
        public required Guid LicenseId { get; init; }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private async Task<PreviousSchema> PreviousSchemaAsync()
    {
        var cs = await _sql.CreateDatabaseAsync();
        var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseSqlServer(cs).Options);
        var migrator = db.GetService<IMigrator>();
        var all = db.Database.GetMigrations().ToList();
        var target = all.Single(m => m.EndsWith("_CustomerProjectionUniqueIdentity"));
        await migrator.MigrateAsync(all[all.IndexOf(target) - 1]);

        // B1 kolon eklemiyor (yalnız indeks), ama sonraki göçler iki tabloya
        // ekledi: Licenses'a SalesSyncS1, WpfCustomerProjections'a
        // CustomerInvoiceBlock. Bugünkü model eski şemaya ikisini de yazamaz;
        // lisans B1 dönemi kolonlarıyla, projeksiyonlar fatura bloğu öncesi
        // kolonlarla, SQL'le açılır (InsertAsync).
        var licenseId = await NewLicenseAsync(cs);
        return new PreviousSchema
        {
            ConnectionString = cs, Db = db, Migrator = migrator, Target = target, LicenseId = licenseId,
        };
    }

    /// <summary>Müşteri ve lisansı B1 dönemi şemasının kolonlarıyla açar —
    /// bugünkü modelle değil, çünkü sonraki göçler Licenses'a kolon ekliyor
    /// (<see cref="CustomerProjectionFullSyncMigrationTests"/> ile aynı yol).</summary>
    private static async Task<Guid> NewLicenseAsync(string connectionString)
    {
        var customerId = Guid.NewGuid();
        var licenseId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Customers (Id, Email, Name, PasswordHash, AuthVersion, CreatedAt, Unsubscribed)
            VALUES (@customerId, @email, N'B1 Göç Testi', @ozet, 0, @now, 0);
            INSERT INTO Licenses (Id, LicenseKey, CustomerId, SkuCode, ActivationSlots, IssuedAt, ExpiresAt, ShopperAppEnabled)
            VALUES (@licenseId, @licenseKey, @customerId, 'STD', 1, @now, @expiresAt, 0);
            """;
        cmd.Parameters.AddWithValue("@customerId", customerId);
        cmd.Parameters.AddWithValue("@email", $"musteri-{Guid.NewGuid():N}@example.test");
        cmd.Parameters.AddWithValue("@ozet", $"h-{Guid.NewGuid():N}");
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@licenseId", licenseId);
        cmd.Parameters.AddWithValue("@licenseKey", "b1m-" + Guid.NewGuid().ToString("N")[..12]);
        cmd.Parameters.AddWithValue("@expiresAt", now.AddYears(1));
        await cmd.ExecuteNonQueryAsync();
        return licenseId;
    }

    private static WpfCustomerProjection Row(
        Guid licenseId, string username, string platform = "tiktok", Guid? mergedInto = null) => new()
    {
        Id = Guid.NewGuid(), LicenseId = licenseId, Platform = platform, Username = username,
        MergedIntoId = mergedInto, UpdatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>Satırları fatura bloğu öncesi kolonlarla, sırayla ve hemen yazar
    /// (<see cref="PreInvoiceBlockRows"/>): kimlik anahtarı EF'in yazacağıyla
    /// aynı, kullanıcı adından türer.</summary>
    private static async Task InsertAsync(PreviousSchema s, params WpfCustomerProjection[] rows)
    {
        foreach (var row in rows) await PreInvoiceBlockRows.InsertProjectionAsync(s.Db, row);
    }

    [Fact]
    public async Task Kopyasiz_veriyle_gecer_ve_kurali_veritabani_koyar()
    {
        await using var s = await PreviousSchemaAsync();
        var otherLicense = await NewLicenseAsync(s.ConnectionString);
        var head = Row(s.LicenseId, "ayse");
        await InsertAsync(s,
            head,
            Row(s.LicenseId, "AYSE", mergedInto: head.Id), // kopya aynı kimliği taşır — filtre dışı
            Row(s.LicenseId, "ayse", platform: "instagram"), // başka platform: başka kişi
            Row(otherLicense, "ayse"));                      // başka lisans: başka kişi

        await s.Migrator.MigrateAsync(s.Target);

        await using (var conn = new SqlConnection(s.ConnectionString))
        {
            await conn.OpenAsync();
            var index = await IndexAsync(conn, CustomerIdentityIndex.Name);
            index.Should().NotBeNull("göç tekil indeksi kurar");
            index!.Value.IsUnique.Should().BeTrue();
            index.Value.Filter.Should().Contain("[MergedIntoId] IS NULL").And.Contain("[IdentityKey]<>N''");
            (await IndexAsync(conn, OldIndex)).Should().BeNull("aynı kolonlardaki tekil olmayan indeksin yerini aldı");
        }

        // Kuralı artık veritabanı koyuyor: aynı kimliğe ikinci asıl kayıt
        // reddedilir (uygulamanın tanıdığı ihlal), kopya ise eklenebilir. Şema
        // hâlâ B1'inki: satırlar yine fatura bloğu öncesi kolonlarla gider.
        var duplicate = async () => await InsertAsync(s, Row(s.LicenseId, " Ayse "));
        (await duplicate.Should().ThrowAsync<SqlException>())
            .Which.Should().Match<SqlException>(e => CustomerIdentityIndex.IsViolation(e));

        await InsertAsync(s, Row(s.LicenseId, "Ayse", mergedInto: head.Id));
    }

    [Fact]
    public async Task Kopyali_asil_kayit_varsa_okunur_mesajla_duser_hicbir_sey_degismez()
    {
        await using var s = await PreviousSchemaAsync();
        await InsertAsync(s, Row(s.LicenseId, "mehmet"), Row(s.LicenseId, "Mehmet"));

        var act = async () => await s.Migrator.MigrateAsync(s.Target);

        (await act.Should().ThrowAsync<SqlException>()).Which.Should().Match<SqlException>(e =>
            e.Number == 50000
            && e.Message == "B1: kopyalı asıl kayıt var — önce merge-customer-identities --all --apply koşun");
        await ShouldBeUntouchedAsync(s);
    }

    /// <summary>
    /// Onarılmamış (NEWID) anahtar göçü DURDURMAZ: NEWID benzersizdir, indekse
    /// çarpamaz. Açılıştaki onarım işi (Migrate'ten sonra kuyruğa alınır) onu
    /// düzeltir; aynı kişinin asıl kaydıyla çakışırsa birleştirip yeniden onarır.
    /// Yalnız boşluktan oluşan kullanıcı adının NEWID anahtarı ise hiç onarılmaz
    /// (boş anahtar yazılmaz) ve zararsız kalır: benzersiz, kimlik değil. Bir kapı
    /// olsaydı bu satır — hiçbir ön denetimde görünmeden — açılışı kalıcı olarak
    /// düşürürdü (prod'da tam olarak bir yalnız-boşluk satırı var).
    /// </summary>
    [Fact]
    public async Task Onarilmamis_kimlik_anahtari_gocu_durdurmaz_acilistaki_onarim_duzeltir()
    {
        await using var s = await PreviousSchemaAsync();
        var head = Row(s.LicenseId, "ayse");
        await InsertAsync(s, head);
        // Geri alma penceresinde kolonu tanımayan imajın açtığı satırlar:
        // IdentityKey hiç verilmez, A1'in NEWID() varsayılanı düşer.
        var sameId = await InsertWithoutIdentityKeyAsync(s, "Ayse");       // asıl kayıtla aynı kişi
        var unrelatedId = await InsertWithoutIdentityKeyAsync(s, "mehmet"); // başka kişi
        var blankId = await InsertWithoutIdentityKeyAsync(s, "   ");        // kimlik değil
        var blankKey = await KeyAsync(s, blankId);

        await s.Migrator.MigrateAsync(s.Target);

        (await s.Db.Database.GetAppliedMigrationsAsync()).Should().Contain(s.Target);
        // Açılıştaki Migrate() zincirin tamamını uygular, onarım ondan sonra
        // koşar: uygulama kodu (birleştirici Orders/Shipments'ı bugünkü modelle
        // yükler) yalnız en son şemada çalışır. Sonraki göçler bu tablonun
        // anahtarlarına dokunmaz.
        await s.Migrator.MigrateAsync();
        s.Db.ChangeTracker.Clear();
        var merge = new CustomerIdentityMergeJob(s.Db, new CustomerIdentityMerger(s.Db));
        var repaired = await new IdentityKeyRepairJob(s.Db, merge, NullLogger<IdentityKeyRepairJob>.Instance)
            .RunAsync(default);

        repaired.Should().Be(2, "ilgisiz satır ilk geçişte, aynı kişinin satırı birleştirmeden sonra düzelir");
        var pair = await s.Db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.Id == head.Id || p.Id == sameId).ToListAsync();
        var canonical = pair.Should().ContainSingle(p => p.MergedIntoId == null, "aynı kişi birleşti").Subject;
        pair.Single(p => p.Id != canonical.Id).MergedIntoId.Should().Be(canonical.Id);
        pair.Should().OnlyContain(p => p.IdentityKey == "ayse");
        (await KeyAsync(s, unrelatedId)).Should().Be("mehmet");
        (await KeyAsync(s, blankId)).Should().Be(blankKey, "boş anahtar yazılmaz: NEWID'de kalır, zararsız");
        (await merge.CountMismatchedKeysAsync(default)).Should().Be(0);
        (await merge.CountDuplicateHeadsAsync(default)).Should().Be(0);
    }

    /// <summary>Göçün kapısı, operatörün kuru çalıştırmada gördüğü "B1 kapısı"
    /// sayımıyla BİREBİR aynı SQL'i koşar. Göç metni sabitten kopyalandı (göç
    /// tarihsel bir belge, uygulama koduna bağlanmaz); kayma burada yakalanır.
    /// Kapı ilk işlemdir: indekse dokunulmadan önce.</summary>
    [Fact]
    public void Gocun_kapisi_kopyali_kisi_sayimiyla_birebir_ayni_ve_ilk_islem()
    {
        var up = new CustomerProjectionUniqueIdentity().UpOperations;

        var gate = up[0].Should().BeOfType<SqlOperation>().Subject;
        gate.Sql.Should().Contain($"IF ({CustomerIdentityMergeJob.DuplicateHeadsSql}) > 0")
            .And.Contain("THROW 50000, N'B1: kopyalı asıl kayıt var — önce merge-customer-identities --all --apply koşun', 1;");
        up.OfType<SqlOperation>().Should().ContainSingle("tek kapı: kopyalı asıl kayıt");
    }

    [Fact]
    public async Task Bos_anahtarli_iki_asil_kayit_indeksi_engellemez()
    {
        // Yalnız boşluktan oluşan kullanıcı adının anahtarı boş: kimlik değil
        // (onarım işi boş anahtar yazmaz, birleştirme onları gruplamaz).
        await using var s = await PreviousSchemaAsync();
        await InsertAsync(s, Row(s.LicenseId, "   "), Row(s.LicenseId, " "));

        await s.Migrator.MigrateAsync(s.Target);

        (await s.Db.Database.GetAppliedMigrationsAsync()).Should().Contain(s.Target);
        await InsertAsync(s, Row(s.LicenseId, "  ")); // üçüncü boş anahtarlı asıl kayıt da serbest
    }

    /// <summary>Eski imajın INSERT'ü: IdentityKey verilmez, NEWID varsayılanı düşer.</summary>
    private static async Task<Guid> InsertWithoutIdentityKeyAsync(PreviousSchema s, string username)
    {
        var id = Guid.NewGuid();
        await using var conn = new SqlConnection(s.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO WpfCustomerProjections (Id, LicenseId, Platform, Username, UpdatedAt)
            VALUES (@id, @licenseId, 'tiktok', @username, SYSDATETIMEOFFSET())
            """;
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@licenseId", s.LicenseId);
        cmd.Parameters.AddWithValue("@username", username);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private static Task<string> KeyAsync(PreviousSchema s, Guid id)
        => s.Db.WpfCustomerProjections.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.Id == id).Select(p => p.IdentityKey).SingleAsync();

    /// <summary>Kapı düştü: göç kayda geçmedi, şema B1 öncesi gibi.</summary>
    private static async Task ShouldBeUntouchedAsync(PreviousSchema s)
    {
        (await s.Db.Database.GetAppliedMigrationsAsync()).Should().NotContain(s.Target);
        await using var conn = new SqlConnection(s.ConnectionString);
        await conn.OpenAsync();
        (await IndexAsync(conn, CustomerIdentityIndex.Name)).Should().BeNull();
        (await IndexAsync(conn, OldIndex)).Should().NotBeNull("kapı ilk adım: eski indekse dokunulmadı");
    }

    private static async Task<(bool IsUnique, string Filter)?> IndexAsync(SqlConnection conn, string name)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT is_unique, ISNULL(filter_definition, N'')
            FROM sys.indexes
            WHERE object_id = OBJECT_ID(N'WpfCustomerProjections') AND name = @name
            """;
        cmd.Parameters.AddWithValue("@name", name);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return (reader.GetBoolean(0), reader.GetString(1));
    }
}
