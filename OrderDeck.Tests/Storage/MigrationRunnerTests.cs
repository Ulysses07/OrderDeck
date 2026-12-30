using Dapper;
using FluentAssertions;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

public class MigrationRunnerTests
{
    [Fact]
    public void Goc050_EskiBagsizEtiketiSerbestSatisSaymaz()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db, EmbeddedMigrationScripts.UpTo(49)).Run();
        using var conn = db.Open();
        conn.Execute("""
            INSERT INTO Customer (Id, Platform, Username, FirstSeenAt, LastSeenAt)
            VALUES (@id, 'instagram', @username, 1, 1);
            INSERT INTO StreamSession (Id, StartedAt) VALUES (@id, 1);
            INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, MessageText, Code, Price, AddedAt)
            VALUES (@id, @id, @id, 'instagram', @username, 'A12', 'A12', 90, 1);
            """, new { id = Guid.NewGuid().ToString("N"), username = $"izleyici-{Guid.NewGuid():N}" });

        new MigrationRunner(db).Run();

        conn.Query<decimal>("SELECT Price FROM Label WHERE IsFreeSale=0 AND ProductId IS NULL AND ProductVariantId IS NULL")
            .Should().Equal(90m);
    }

    [Fact]
    public void Run_creates_all_tables_at_version_5_with_dropped_legacy_columns()
    {
        using var db = new InMemorySqlite();
        var runner = new MigrationRunner(db);

        runner.Run();

        using var conn = db.Open();
        var tables = conn.Query<string>(
            "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name").AsList();
        tables.Should().Contain(new[]
        {
            "Customer", "Giveaway", "GiveawayParticipant", "Label",
            "Payment", "Settings", "StreamSession", "_meta"
        });
        // Migration 011 dropped the LabelBackup metadata table (backups
        // are now first-class Labels with IsTentativeBackup=1).
        tables.Should().NotContain("LabelBackup");

        var version = conn.ExecuteScalar<int>("SELECT SchemaVersion FROM _meta WHERE Id = 1");
        version.Should().Be(57);

        // Göç 055: hedefi henüz yerelde olmayan müşteri yönlendirmesi bekletilir.
        tables.Should().Contain("CustomerPendingRedirect");

        // Migration 018 added the Shipment table for kümülatif kargo dosyası.
        tables.Should().Contain("Shipment");

        // Migration 025 added the catalog replica tables (salt-okunur replika).
        tables.Should().Contain("CatalogProduct");
        tables.Should().Contain("CatalogVariant");
        tables.Should().Contain("CatalogCategory");

        // Migration 026 dropped the local product layer: katalogun tek sahibi
        // sunucu, yerel tanım kalmadı.
        tables.Should().NotContain("Product");
        tables.Should().NotContain("ProductSize");

        // Migration 029 added the stock balance replica + its pull cursor.
        tables.Should().Contain("CatalogStockBalance");
        tables.Should().Contain("CatalogStockCursor");

        // Göç 038 (R6-04): sync imleçleri veriyle aynı dosyada yaşasın diye
        // SyncCursor tablosu geldi.
        tables.Should().Contain("SyncCursor");

        // Migration 030 ayırdı: SyncedAt outbox bayrağı, StockSyncedAt ise
        // "sunucu bu satırı stok defterine yazdı mı" damgası.
        conn.Query<string>("SELECT name FROM pragma_table_info('Label')")
            .Should().Contain("StockSyncedAt");
        conn.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM pragma_table_info('Label')
            WHERE name = 'StockWaitLicenseId' AND type = 'TEXT' AND "notnull" = 0 AND dflt_value IS NULL
            """).Should().Be(1);
        conn.ExecuteScalar<int>("""
            SELECT COUNT(*) FROM pragma_table_info('Label')
            WHERE name = 'StockInReplica' AND type = 'INTEGER' AND "notnull" = 1 AND dflt_value = '0'
            """).Should().Be(1);

        var customerColumns = conn.Query<string>(
            "SELECT name FROM pragma_table_info('Customer')").AsList();
        customerColumns.Should().Contain(new[]
            { "TotalLabelsPrinted", "TotalAmount", "BlacklistedAt", "Notes", "IsBlacklisted" });
        customerColumns.Should().NotContain(new[]
            { "TrustScore", "TotalOrders", "CompletedOrders", "CancelledOrders" });

        // Göç 031: okutma yolu barkodu indeksten buluyor. İndekssiz sorgu
        // her okutmada tam tarama olurdu — yayın sırasında hissedilir.
        conn.Query<string>(
            "SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='CatalogVariant'")
            .Should().Contain("IX_CatalogVariant_Barcode");
    }

    [Fact]
    public void Run_is_idempotent()
    {
        using var db = new InMemorySqlite();
        var runner = new MigrationRunner(db);

        runner.Run();
        runner.Run();

        using var conn = db.Open();
        var version = conn.ExecuteScalar<int>("SELECT SchemaVersion FROM _meta WHERE Id = 1");
        version.Should().Be(57);
    }

    /// <summary>
    /// Göç 055 (yazım düzeltmesi T19W, bütün dal düzeltmesi madde 31): yalnız yerel bekleyen yönlendirme ve silinmiş asıl kayıt
    /// tablolarını ekler — müşteri satırları ve yönlendirmeler aynen kalır, tablolar boş doğar. Ekleyici olmayan tek değişiklik
    /// müşteri akışının çekiş imlecinin geri sarılmasıdır (madde 32, <see cref="Goc055_musteri_akisini_bir_kez_bastan_okutur_gonderim_imlecine_dokunmaz"/>);
    /// bu düzende imleç satırı yok. Yalnız yerleşik SQL: önceki sürümün koşucusu (054'e kadar) yeni şemada iş yapmaz, tabloları
    /// okumaz.
    /// </summary>
    [Fact]
    public void Goc055_iki_yerel_tablo_ekler_imlec_disinda_var_olan_satirlar_degismez_onceki_surum_dokunmaz()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db, EmbeddedMigrationScripts.UpTo(54)).Run();
        using var conn = db.Open();
        conn.Execute("""
            INSERT INTO Customer (Id, Platform, Username, FirstSeenAt, LastSeenAt) VALUES (@id, 'instagram', @username, 1, 1);
            INSERT INTO CustomerRedirect (FromId, ToId, At) VALUES (@from, @id, 1);
            """, new { id = Guid.NewGuid().ToString("N"), from = Guid.NewGuid().ToString("N"), username = $"izleyici-{Guid.NewGuid():N}" });
        var columns = SchemaDigest.Columns(conn);
        var before = SchemaDigest.Of(conn, columns);

        new MigrationRunner(db).Run();

        conn.ExecuteScalar<int>("SELECT SchemaVersion FROM _meta WHERE Id = 1").Should().Be(57);
        SchemaDigest.Of(conn, columns).Should().Be(before, "tablolar eklenir; çekiş imleci dışında var olan satırlar değişmez");
        conn.Query<string>("SELECT name FROM pragma_table_info('CustomerPendingRedirect') ORDER BY cid")
            .Should().Equal("FromId", "ToId", "At");
        conn.ExecuteScalar<long>("SELECT COUNT(*) FROM CustomerPendingRedirect").Should().Be(0);
        conn.ExecuteScalar<long>(
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_CustomerPendingRedirect_ToId'")
            .Should().Be(1);
        conn.Query<string>("SELECT name FROM pragma_table_info('CustomerPurgedCanonical') ORDER BY cid")
            .Should().Equal("Id", "PurgedAt");
        conn.ExecuteScalar<long>("SELECT COUNT(*) FROM CustomerPurgedCanonical").Should().Be(0);

        new MigrationRunner(db, EmbeddedMigrationScripts.UpTo(54)).Run();
        conn.ExecuteScalar<int>("SELECT SchemaVersion FROM _meta WHERE Id = 1").Should().Be(57,
            "önceki sürümün koşucusu yeni şemada no-op");
    }

    /// <summary>
    /// Göç 055, bütün dal düzeltmesi madde 32 (T19W S5): 055'li ilk açılışta müşteri değişiklik akışı bir kez baştan okunur. Eski
    /// sürüm hedefi yerelde olmayan yönlendirmeyi kalıcı olarak geçmişti ("@" ikizi birleştirmesinin eski öksüzleri dahil); akış
    /// onları ancak yeniden okunursa yeniden verir. Yalnız çekiş imleci geri sarılır (her lisansın <c>customer-changes-in</c>'i);
    /// gönderim imleci sıfırlanmaz (yerel değişiklikler yeniden gönderilmez), form ve satış akışı imleçleri değişmez. Bir kez:
    /// tek seferlik bayrak göçün kendisidir (sürüm 55), ikinci açılışta göç koşmaz, imleç ilerlediği yerde kalır.
    /// </summary>
    [Fact]
    public void Goc055_musteri_akisini_bir_kez_bastan_okutur_gonderim_imlecine_dokunmaz()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db, EmbeddedMigrationScripts.UpTo(54)).Run();
        var (first, second) = ($"lisans-{Guid.NewGuid():N}", $"lisans-{Guid.NewGuid():N}");
        var cursors = new SyncCursorRepository(db);
        cursors.Upsert(CustomerChangesPullService.CursorName, first, seq: 900);
        cursors.Upsert(CustomerChangesPullService.CursorName, second, seq: 40);
        cursors.Upsert(WpfCustomerProjectionSyncService.CursorName, first, seq: 77);
        cursors.Upsert("sales-changes-in", first, seq: 5);
        var formLastId = Guid.NewGuid();
        cursors.Upsert("intake-form-in", first, updatedAt: DateTimeOffset.UtcNow, lastId: formLastId);

        new MigrationRunner(db).Run();

        cursors.Get(CustomerChangesPullService.CursorName, first)!.Seq.Should().Be(0, "ilk açılışta akış baştan okunur");
        cursors.Get(CustomerChangesPullService.CursorName, second)!.Seq.Should().Be(0, "her lisansın akışı");
        cursors.Get(WpfCustomerProjectionSyncService.CursorName, first)!.Seq.Should().Be(77, "gönderim imleci sıfırlanmaz");
        cursors.Get("sales-changes-in", first)!.Seq.Should().Be(5, "satış akışı imleci değişmez");
        cursors.Get("intake-form-in", first)!.LastId.Should().Be(formLastId, "form imleci değişmez");

        cursors.Upsert(CustomerChangesPullService.CursorName, first, seq: 900);   // akış yeniden ilerledi
        new MigrationRunner(db).Run();                                           // ikinci açılış
        cursors.Get(CustomerChangesPullService.CursorName, first)!.Seq.Should().Be(900, "bir kez: ikinci açılışta geri sarılmaz");
    }

    [Fact]
    public void Goc057_UrunBarkoduTablosunuKurar_VarOlanSatirlarDegismez()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db, EmbeddedMigrationScripts.UpTo(56)).Run();
        using var conn = db.Open();
        conn.Execute("""
            INSERT INTO CatalogProduct (Id, Code, CodeNormalized, Name, DefaultPrice, UpdatedAt)
            VALUES ('p1', 'SK00001', 'SK00001', 'Örnek Elbise', 100, 0);
            INSERT INTO CatalogBroadcastCode (ProductId, SellerAxisValue, Code, CodeNormalized, CreatedAt, SortOrder)
            VALUES ('p1', NULL, 'ATEŞ', 'ATES', 0, 0);
            """);
        var columns = SchemaDigest.Columns(conn);
        var before = SchemaDigest.Of(conn, columns);

        new MigrationRunner(db).Run();

        conn.ExecuteScalar<int>("SELECT SchemaVersion FROM _meta WHERE Id = 1").Should().Be(57);
        SchemaDigest.Of(conn, columns).Should().Be(before, "göç yalnız tablo ekler");
        conn.Query<(string Name, string Type, long NotNull)>(
                @"SELECT name, type, ""notnull"" FROM pragma_table_info('CatalogProductBarcode') ORDER BY cid")
            .Should().Equal(("ProductId", "TEXT", 1L), ("SellerAxisValue", "TEXT", 0L), ("Barcode", "TEXT", 1L));
        conn.Query<(string Name, long Unique)>(
                @"SELECT name, ""unique"" FROM pragma_index_list('CatalogProductBarcode') ORDER BY name")
            .Should().Equal(("IX_CatalogProductBarcode_Barcode", 0L), ("IX_CatalogProductBarcode_ProductId", 0L));
        conn.Query<(string IndexName, string ColumnName)>(
                @"SELECT il.name AS IndexName, ii.name AS ColumnName
                  FROM pragma_index_list('CatalogProductBarcode') il, pragma_index_info(il.name) ii
                  ORDER BY il.name, ii.seqno")
            .Should().Equal(("IX_CatalogProductBarcode_Barcode", "Barcode"), ("IX_CatalogProductBarcode_ProductId", "ProductId"));
        conn.ExecuteScalar<long>("SELECT COUNT(*) FROM pragma_foreign_key_list('CatalogProductBarcode')").Should().Be(0);

        new MigrationRunner(db, EmbeddedMigrationScripts.UpTo(56)).Run();
        conn.ExecuteScalar<int>("SELECT SchemaVersion FROM _meta WHERE Id = 1")
            .Should().Be(57, "önceki sürümün koşucusu yeni şemada iş yapmaz");
    }

    [Fact]
    public void GomuluGocNumaralari_TekilArdisikVeKendiSurumunuYazar()
    {
        var scripts = EmbeddedMigrationScripts.UpTo(int.MaxValue);

        // MigrationRunner aynı numaralı ikinci betiği temiz kurulumda da sessizce atlar (MigrationRunner.cs:107-112).
        scripts.Select(s => s.Version).Should().Equal(Enumerable.Range(1, scripts.Count));
        scripts.Should().OnlyContain(s => s.Sql.Contains($"UPDATE _meta SET SchemaVersion = {s.Version} WHERE Id = 1"));
    }

    [Fact]
    public void Migration_006_adds_Address_column_to_Customer()
    {
        using var db = new InMemorySqlite();
        var runner = new MigrationRunner(db);
        runner.Run();

        using var conn = db.Open();
        var hasAddress = conn.ExecuteScalar<int>(@"
            SELECT COUNT(*) FROM pragma_table_info('Customer') WHERE name = 'Address'");
        hasAddress.Should().Be(1);
    }

    [Fact]
    public void Run_AppliesMigration007_AddsPhoneColumn()
    {
        using var db = new InMemorySqlite();
        var runner = new MigrationRunner(db);
        runner.Run();

        using var conn = db.Open();
        var hasPhone = conn.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM pragma_table_info('Customer') WHERE name = 'Phone'");
        hasPhone.Should().Be(1);

        var version = conn.ExecuteScalar<int>("SELECT SchemaVersion FROM _meta WHERE Id = 1");
        version.Should().BeGreaterThanOrEqualTo(8);
    }

    [Fact]
    public void Migration_023_adds_City_and_District_to_Customer()
    {
        using var db = new InMemorySqlite();
        var runner = new MigrationRunner(db);
        runner.Run();

        using var conn = db.Open();
        var columns = conn.Query<string>(
            "SELECT name FROM pragma_table_info('Customer')").AsList();
        columns.Should().Contain(new[] { "City", "District" });
    }
}
