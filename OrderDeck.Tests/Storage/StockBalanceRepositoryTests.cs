using Dapper;
using FluentAssertions;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

public class StockBalanceRepositoryTests
{
    private static StockBalanceRepository Build(out InMemorySqlite db)
    {
        db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        return new StockBalanceRepository(db);
    }

    [Fact]
    public void GetCursor_returns_seeded_beginning_of_time()
    {
        var repo = Build(out var db);
        using (db)
        {
            var cursor = repo.GetCursor();

            cursor.CreatedAt.Should().Be(DateTimeOffset.MinValue);
            cursor.Id.Should().Be(Guid.Empty);
        }
    }

    [Fact]
    public void ApplyPage_writes_balances_and_advances_cursor()
    {
        var repo = Build(out var db);
        using (db)
        {
            var pid = Guid.NewGuid().ToString("N");
            var vid = Guid.NewGuid().ToString("N");
            var at = new DateTimeOffset(2026, 8, 15, 10, 0, 0, TimeSpan.Zero);
            var cid = Guid.NewGuid();

            repo.ApplyPage(new[]
            {
                new CatalogStockBalance(pid, vid, 7),
                new CatalogStockBalance(pid, null, 3),
            }, new StockCursor(at, cid));

            var rows = repo.GetForProduct(pid);
            rows.Should().HaveCount(2);
            rows.Should().ContainEquivalentOf(new CatalogStockBalance(pid, vid, 7));
            rows.Should().ContainEquivalentOf(new CatalogStockBalance(pid, null, 3));

            var cursor = repo.GetCursor();
            cursor.CreatedAt.Should().Be(at);
            cursor.Id.Should().Be(cid);
        }
    }

    [Fact]
    public void ApplyPage_replaces_instead_of_summing()
    {
        var repo = Build(out var db);
        using (db)
        {
            var pid = Guid.NewGuid().ToString("N");
            var vid = Guid.NewGuid().ToString("N");
            var c1 = new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid());
            var c2 = new StockCursor(DateTimeOffset.UnixEpoch.AddMinutes(1), Guid.NewGuid());

            repo.ApplyPage(new[] { new CatalogStockBalance(pid, vid, 7) }, c1);
            repo.ApplyPage(new[] { new CatalogStockBalance(pid, vid, 4) }, c2);

            // 11 DEĞİL 4: sunucu mutlak bakiye gönderiyor, istemci toplamıyor.
            repo.GetForProduct(pid).Should()
                .ContainSingle().Which.Quantity.Should().Be(4);
        }
    }

    [Fact]
    public void ApplyPage_deduplicates_product_level_rows_despite_null_variant()
    {
        var repo = Build(out var db);
        using (db)
        {
            var pid = Guid.NewGuid().ToString("N");

            repo.ApplyPage(new[] { new CatalogStockBalance(pid, null, 5) },
                new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()));
            repo.ApplyPage(new[] { new CatalogStockBalance(pid, null, 2) },
                new StockCursor(DateTimeOffset.UnixEpoch.AddMinutes(1), Guid.NewGuid()));

            // SQLite'ta UNIQUE iki NULL'u eşit saymaz; tekillik "IS" ile
            // yapılan elle silmeden geliyor. Bu test o silmenin bekçisi.
            repo.GetForProduct(pid).Should()
                .ContainSingle().Which.Quantity.Should().Be(2);
        }
    }

    /// <summary>
    /// Silme yalnız sayfadaki ANAHTARI vurmalı. Ölçüldü: DELETE'ten varyant
    /// koşulu çıkarıldığında paketin geri kalanı yeşil kalıyor, çünkü her test
    /// ya ürün başına tek satır yazıyor ya da bütün satırları aynı sayfada
    /// yazıyor — kayıp hemen geri ekleniyor. Üretimde ise tek varyant taşıyan
    /// bir sayfa o ürünün diğer bakiyelerini siler ve sonraki bir sayfa
    /// tesadüfen kapsayana dek silinmiş kalırlar.
    /// </summary>
    [Fact]
    public void ApplyPage_leaves_untouched_keys_of_the_same_product_alone()
    {
        var repo = Build(out var db);
        using (db)
        {
            var pid = Guid.NewGuid().ToString("N");
            var a = Guid.NewGuid().ToString("N");
            var b = Guid.NewGuid().ToString("N");

            repo.ApplyPage(new[]
            {
                new CatalogStockBalance(pid, a, 7),
                new CatalogStockBalance(pid, b, 5),
                new CatalogStockBalance(pid, null, 3),
            }, new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()));

            repo.ApplyPage(new[] { new CatalogStockBalance(pid, a, 6) },
                new StockCursor(DateTimeOffset.UnixEpoch.AddMinutes(1), Guid.NewGuid()));

            var rows = repo.GetForProduct(pid);
            rows.Should().HaveCount(3);
            rows.Should().ContainEquivalentOf(new CatalogStockBalance(pid, a, 6));
            rows.Should().ContainEquivalentOf(new CatalogStockBalance(pid, b, 5));
            rows.Should().ContainEquivalentOf(new CatalogStockBalance(pid, null, 3));
        }
    }

    [Fact]
    public void ApplyPage_with_empty_page_still_advances_cursor()
    {
        var repo = Build(out var db);
        using (db)
        {
            var at = new DateTimeOffset(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);
            var cid = Guid.NewGuid();

            repo.ApplyPage(Array.Empty<CatalogStockBalance>(), new StockCursor(at, cid));

            repo.GetCursor().Should().Be(new StockCursor(at, cid));
        }
    }

    [Fact]
    public void GetForProduct_returns_empty_for_unknown_product()
    {
        var repo = Build(out var db);
        using (db)
        {
            repo.GetForProduct(Guid.NewGuid().ToString("N")).Should().BeEmpty();
        }
    }

    [Fact]
    public void GetForProduct_ignores_other_products()
    {
        var repo = Build(out var db);
        using (db)
        {
            var a = Guid.NewGuid().ToString("N");
            var b = Guid.NewGuid().ToString("N");

            repo.ApplyPage(new[]
            {
                new CatalogStockBalance(a, null, 1),
                new CatalogStockBalance(b, null, 2),
            }, new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()));

            repo.GetForProduct(a).Should().ContainSingle().Which.Quantity.Should().Be(1);
        }
    }

    // ── R10-D03: imleç + replika hedef lisansa bağlı ─────────────────────

    [Fact]
    public void EnsureTarget_ilk_cagri_sahipsiz_imleci_devralir_ve_yeniden_kurar()
    {
        var repo = Build(out var db);
        using (db)
        {
            // Göç 040 sonrası sahip NULL = "hangi lisansla ilerletildiği
            // bilinmiyor" → güvenli taraf yeniden kurulum. Ama boş replikayı
            // devralmak görünür bir şey değiştirmez → DiscardedStale false
            // (yoksa taze kurulumda ilk tur gereksiz bildirim atardı).
            var (cursor, discarded) = repo.EnsureTarget("LDK-A");

            discarded.Should().BeFalse("atılacak bayat satır yoktu");
            cursor.Should().Be(new StockCursor(DateTimeOffset.MinValue, Guid.Empty));

            // Aynı sahiple ikinci çağrı no-op: imleç korunur.
            var at = new DateTimeOffset(2026, 9, 14, 9, 0, 0, TimeSpan.Zero);
            var cid = Guid.NewGuid();
            repo.ApplyPage(Array.Empty<CatalogStockBalance>(), new StockCursor(at, cid), "LDK-A");

            var (cursor2, discarded2) = repo.EnsureTarget("LDK-A");
            discarded2.Should().BeFalse();
            cursor2.Should().Be(new StockCursor(at, cid));
        }
    }

    [Fact]
    public void EnsureTarget_sahip_degisince_replikayi_bosaltir_ve_imleci_sifirlar()
    {
        var repo = Build(out var db);
        using (db)
        {
            repo.EnsureTarget("LDK-A");
            var pid = Guid.NewGuid().ToString("N");
            repo.ApplyPage(new[] { new CatalogStockBalance(pid, null, 7) },
                new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()), "LDK-A");

            var (cursor, discarded) = repo.EnsureTarget("LDK-B");

            discarded.Should().BeTrue("eski hedefin satırları atıldı, UI bildirimi gerekli");
            cursor.Should().Be(new StockCursor(DateTimeOffset.MinValue, Guid.Empty));
            // Eski hedefin bakiyeleri yeni hedefe TAŞINMAZ.
            repo.GetForProduct(pid).Should().BeEmpty();
        }
    }

    [Fact]
    public void ApplyPage_sahip_uyusmazsa_hicbir_sey_yazmaz()
    {
        var repo = Build(out var db);
        using (db)
        {
            repo.EnsureTarget("LDK-A");
            var beforeCursor = repo.GetCursor();
            var pid = Guid.NewGuid().ToString("N");

            // Uçuşta kalmış sayfa: hedef bu arada B'ye geçmişken A adına yazım.
            // Karar D02'yle aynı desen: üstünlük uygulanan yazıda.
            repo.EnsureTarget("LDK-B");
            var applied = repo.ApplyPage(new[] { new CatalogStockBalance(pid, null, 9) },
                new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()), "LDK-A");

            applied.Should().BeFalse();
            repo.GetForProduct(pid).Should().BeEmpty("bayat sayfa yeni hedefin replikasına sızmamalı");
            repo.GetCursor().Should().Be(
                new StockCursor(DateTimeOffset.MinValue, Guid.Empty),
                "imleç de ilerlememeli — transaction bütünüyle geri alınır");
        }
    }

    // ── S23: bekleme son sayfanın işleminde kapanır ─────────────────────

    private static string SeedWait(InMemorySqlite db, string pid, long? stockSyncedAt, Guid? license)
    {
        var id = Guid.NewGuid().ToString("N");
        using var c = db.Open();
        c.Execute("""
            INSERT OR IGNORE INTO Customer (Id, Platform, Username, FirstSeenAt, LastSeenAt)
            VALUES ('c1', 'instagram', '@a', 1, 1);
            INSERT OR IGNORE INTO StreamSession (Id, StartedAt) VALUES ('s1', 1);
            INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, MessageText, Price, AddedAt,
                               ProductId, SyncedAt, StockSyncedAt, StockWaitLicenseId, StockInReplica)
            VALUES (@id, 's1', 'c1', 'instagram', '@a', '', 90, 1, @pid, @stockSyncedAt, @stockSyncedAt,
                    @license, 1);
            """, new { id, pid, stockSyncedAt, license = license?.ToString("N") });
        return id;
    }

    private static (long? StockSyncedAt, string? Wait, long InReplica, long? SyncedAt, long Revision) Stamps(
        InMemorySqlite db, string id)
    {
        using var c = db.Open();
        return c.QuerySingle<(long?, string?, long, long?, long)>(
            "SELECT StockSyncedAt, StockWaitLicenseId, StockInReplica, SyncedAt, Revision FROM Label WHERE Id = @id",
            new { id });
    }

    [Fact]
    public void SonSayfa_YalnizAyniLisansinEsigiGecmisBeklemeleriniKapatir()
    {
        var repo = Build(out var db);
        using (db)
        {
            var pid = Guid.NewGuid().ToString("N");
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            var closes = SeedWait(db, pid, 1000, a);
            var onThreshold = SeedWait(db, pid, 1001, a);   // 1001 + 120 = 1121, kesin büyük değil
            var otherLicense = SeedWait(db, pid, 900, b);
            var keyA = $"lisans-{Guid.NewGuid():N}";
            repo.EnsureTarget(keyA);

            var closed = repo.ApplyPage([], new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()),
                keyA, () => true, new StockWaitCompletion(a, 1121));

            closed.Should().Be(1, "boş son sayfa da kapatır");
            Stamps(db, closes).Should().Be((1000L, null, 1L, 1000L, 0L),
                "yalnız bekleme lisansı boşalır; damga, StockInReplica, iletim ve revizyon kalır");
            Stamps(db, onThreshold).Wait.Should().Be(a.ToString("N"));
            Stamps(db, otherLicense).Wait.Should().Be(b.ToString("N"), "A'nın turu B'nin beklemesini kapatmaz");
        }
    }

    [Fact]
    public void SonSayfa_KapanisBozulursaSayfaImlecVeKapanisBirlikteGeriAlinir()
    {
        var repo = Build(out var db);
        using (db)
        {
            var pid = Guid.NewGuid().ToString("N");
            var license = Guid.NewGuid();
            var id = SeedWait(db, pid, 1000, license);
            var keyA = $"lisans-{Guid.NewGuid():N}";
            repo.EnsureTarget(keyA);
            repo.ApplyPage([new CatalogStockBalance(pid, null, 20)],
                new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()), keyA).Should().BeTrue();
            var before = repo.GetCursor();
            using (var c = db.Open())
                c.Execute("""
                    CREATE TRIGGER KapanisHatasi BEFORE UPDATE OF StockWaitLicenseId ON Label
                    BEGIN SELECT RAISE(ABORT, 'kapanış hatası'); END;
                    """);

            FluentActions.Invoking(() => repo.ApplyPage([new CatalogStockBalance(pid, null, 19)],
                    new StockCursor(DateTimeOffset.UnixEpoch.AddMinutes(1), Guid.NewGuid()), keyA,
                    () => true, new StockWaitCompletion(license, 2000)))
                .Should().Throw<Microsoft.Data.Sqlite.SqliteException>();

            repo.GetForProduct(pid).Should().ContainSingle().Which.Quantity.Should().Be(20);
            repo.GetCursor().Should().Be(before);
            Stamps(db, id).Wait.Should().Be(license.ToString("N"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SecimDegistiyseYaDaSahipUyusmazsa_SayfaVeKapanisYazilmaz(bool sahip)
    {
        var repo = Build(out var db);
        using (db)
        {
            var pid = Guid.NewGuid().ToString("N");
            var license = Guid.NewGuid();
            var id = SeedWait(db, pid, 1000, license);
            var keyA = $"lisans-{Guid.NewGuid():N}";
            repo.EnsureTarget(keyA);
            if (sahip) repo.EnsureTarget($"lisans-{Guid.NewGuid():N}");

            repo.ApplyPage([new CatalogStockBalance(pid, null, 19)],
                    new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()), keyA,
                    () => sahip, new StockWaitCompletion(license, 2000))
                .Should().BeNull();

            repo.GetForProduct(pid).Should().BeEmpty();
            repo.GetCursor().Should().Be(new StockCursor(DateTimeOffset.MinValue, Guid.Empty));
            Stamps(db, id).Wait.Should().Be(license.ToString("N"));
        }
    }

    [Fact]
    public void Negative_quantity_round_trips()
    {
        var repo = Build(out var db);
        using (db)
        {
            var pid = Guid.NewGuid().ToString("N");

            repo.ApplyPage(new[] { new CatalogStockBalance(pid, null, -3) },
                new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()));

            repo.GetForProduct(pid).Should().ContainSingle().Which.Quantity.Should().Be(-3);
        }
    }
}
