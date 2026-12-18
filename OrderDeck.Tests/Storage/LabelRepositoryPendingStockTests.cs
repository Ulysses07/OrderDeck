using Dapper;
using FluentAssertions;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

/// <summary>
/// Gösterilen bakiyenin yerel yarısı. Sunucunun onayladığı düşüm de
/// uygun stok turuna kadar kartta kalır.
/// </summary>
public class LabelRepositoryPendingStockTests
{
    // Label'ın SessionId ve CustomerId'si FK ile korunuyor ve InMemorySqlite
    // bağlantı dizesinde "Foreign Keys=true" var — ham INSERT çalışmaz, önce
    // oturum ve müşteri açılmalı. Kalıp LabelRepositoryProductCountTests'ten.
    private static (InMemorySqlite Db, LabelRepository Repo) Fx()
    {
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        new SessionRepository(db).Insert(
            new StreamSession("s1", null, 100, null, new[] { "instagram" }, null));
        new CustomerRepository(db).Insert(
            new Customer("c1", "instagram", "@a", null, null, 100, 100,
                false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));
        return (db, new LabelRepository(db));
    }

    private static Label Row(string id, string productId, string? variantId,
                             bool shippingFee = false, bool tentative = false,
                             long? syncedAt = null) =>
        new(id, "s1", "c1", "instagram", "@a", "mesaj", "A12", 100m, 150, 200,
            IsTentativeBackup: tentative, IsShippingFee: shippingFee,
            SyncedAt: syncedAt, ProductId: productId, ProductVariantId: variantId);

    [Theory]
    [InlineData(49)]
    [InlineData(50)]
    public void Goc051_EskiBekleyeniSahipsizKorur_OnayliyiYenidenDusmez(int surum)
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db, EmbeddedMigrationScripts.UpTo(surum)).Run();
        var pid = Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid().ToString("N");
        var other = Guid.NewGuid().ToString("N");
        using var conn = db.Open();
        conn.Execute("""
            INSERT INTO Customer (Id, Platform, Username, FirstSeenAt, LastSeenAt)
            VALUES (@id, 'instagram', @username, 1, 1);
            INSERT INTO StreamSession (Id, StartedAt) VALUES (@id, 1);
            INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, MessageText, Price, AddedAt,
                               ProductId, StockSyncedAt, SyncedAt)
            VALUES (@id, @id, @id, 'instagram', @username, '', 90, 1, @pid, NULL, NULL),
                   (@other, @id, @id, 'instagram', @username, '', 90, 2, @pid, 10, NULL);
            """, new { id, other, pid, username = $"izleyici-{Guid.NewGuid():N}" });

        new MigrationRunner(db).Run();

        var repo = new LabelRepository(db);
        repo.GetPendingStockDeltas(pid).Should().Equal(new PendingStockDelta(pid, null, 1));
        conn.ExecuteScalar<int>("SELECT COUNT(*) FROM Label WHERE StockWaitLicenseId IS NOT NULL").Should().Be(0);
        var licenseId = Guid.NewGuid();
        repo.MarkSyncedBatch([new(id, 0, 1), new(other, 0, 1)], 40, licenseId);
        repo.HasUnsynced().Should().BeFalse();
        repo.GetPendingStockDeltas(pid).Should().Equal(new PendingStockDelta(pid, null, 1));
        conn.QuerySingle<(long, string)>("SELECT StockSyncedAt, StockWaitLicenseId FROM Label WHERE Id=@id", new { id })
            .Should().Be((40L, licenseId.ToString("N")));
        conn.QuerySingle<(long, string?)>("SELECT StockSyncedAt, StockWaitLicenseId FROM Label WHERE Id=@other", new { other })
            .Should().Be((10L, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TekilVeKargoBagliOnay_IlkDamgaVeLisansKorunur(bool kargo)
    {
        var (db, repo) = Fx();
        using var disposer = db;
        using var conn = db.Open();
        var pid = Guid.NewGuid().ToString("N");
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var id = Guid.NewGuid().ToString("N");
        var shipment = Guid.NewGuid().ToString("N");
        repo.Insert(Row(id, pid, null));
        conn.Execute("UPDATE SalesSyncState SET Mode=1 WHERE Id=1");
        void Ack(long now, long rev, Guid licenseId)
        {
            if (kargo) repo.MarkSyncedBatch([new(id, rev, 1, true, shipment)], now, licenseId);
            else repo.MarkSynced(id, now, rev, licenseId);
        }
        Ack(100, 0, first);
        repo.GetPendingStockDeltas(pid).Should().Equal(new PendingStockDelta(pid, null, 1));
        repo.HasUnsynced().Should().BeFalse();
        repo.GetById(id)!.ShipmentId.Should().Be(kargo ? shipment : null);
        repo.MarkPrinted([id], 110);
        Ack(200, 1, second);
        (long? Time, string? Owner) Wait() => conn.QuerySingle<(long?, string?)>(
            "SELECT StockSyncedAt, StockWaitLicenseId FROM Label WHERE Id=@id", new { id });
        Wait().Should().Be((100L, first.ToString("N")));
        repo.MarkCancelled([id], 210, CancelReasonCodes.Customer);
        Ack(220, 1, second);
        Wait().Should().Be((null, null));
        repo.HasUnsynced().Should().BeTrue();
        Ack(230, 2, second);
        Wait().Should().Be((230L, second.ToString("N")));
        repo.GetPendingStockDeltas(pid).Should().Equal(new PendingStockDelta(pid, null, 1));
    }

    [Fact]
    public void Counts_unsynced_labels_per_variant()
    {
        var (db, repo) = Fx();
        using var _ = db;

        var pid = Guid.NewGuid().ToString("N");
        var vid = Guid.NewGuid().ToString("N");
        repo.Insert(Row("l1", pid, vid));
        repo.Insert(Row("l2", pid, vid));
        repo.Insert(Row("l3", pid, null));

        var deltas = repo.GetPendingStockDeltas(pid);

        deltas.Should().HaveCount(2);
        deltas.Single(d => d.ProductVariantId == vid).PendingCount.Should().Be(2);
        deltas.Single(d => d.ProductVariantId == null).PendingCount.Should().Be(1);
    }

    [Fact]
    public void Excludes_synced_shipping_and_backup_labels()
    {
        var (db, repo) = Fx();
        using var _ = db;

        var pid = Guid.NewGuid().ToString("N");
        repo.Insert(Row("l1", pid, null));                        // sayılır
        repo.Insert(Row("l2", pid, null, syncedAt: 2000));        // sunucuya gitti
        repo.Insert(Row("l3", pid, null, shippingFee: true));     // kargo bedeli
        repo.Insert(Row("l4", pid, null, tentative: true));       // onaysız yedek

        repo.GetPendingStockDeltas(pid).Should()
            .ContainSingle().Which.PendingCount.Should().Be(1);

        repo.MarkSyncedBatch([new("l3", 0, 1), new("l4", 0, 1)], 3000, Guid.NewGuid()).Should().Be(2);
        using var c = db.Open();
        c.ExecuteScalar<int>("SELECT COUNT(*) FROM Label WHERE StockWaitLicenseId IS NOT NULL").Should().Be(0);
    }

    [Fact]
    public void Excludes_cancelled_labels_yalniz_bekleme_bitince()
    {
        var (db, repo) = Fx();
        using var _ = db;

        var pid = Guid.NewGuid().ToString("N");
        repo.Insert(Row("l1", pid, null));
        repo.Insert(Row("l2", pid, null));
        // Insert kasıtlı olarak CancelledAt yazmıyor; iptal sonradan oluyor.
        repo.MarkCancelled(new[] { "l2" }, 300, "test");
        repo.GetPendingStockDeltas(pid).Should().ContainSingle().Which.PendingCount.Should().Be(2);

        // İptalin onayı ve uygun stok turu tamamlandı.
        using var conn = db.Open();
        conn.Execute("UPDATE Label SET SyncedAt=400, StockSyncedAt=400, StockWaitLicenseId=NULL WHERE Id='l2'");

        repo.GetPendingStockDeltas(pid).Should()
            .ContainSingle().Which.PendingCount.Should().Be(1);
    }

    // Kart = son mutlak replika − bekleyen düşümler.
    private static StockBalanceProvider Card(InMemorySqlite db, LabelRepository repo, string pid, int replica)
    {
        var balances = new StockBalanceRepository(db);
        balances.ApplyPage([new CatalogStockBalance(pid, null, replica)],
            new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid())).Should().BeTrue();
        return new StockBalanceProvider(balances, repo);
    }

    [Fact]
    public void YerlesmisSatisIptal_KartIkiEksikGostermez()
    {
        var (db, repo) = Fx();
        using var _ = db;
        var pid = Guid.NewGuid().ToString("N");
        // Onaylanmış ve stok turu bitmiş satış: düşümü replikada (gerçek 20 → 19).
        repo.Insert(Row("l1", pid, null, syncedAt: 1000));
        var card = Card(db, repo, pid, 19);
        card.ForProduct(pid).Total.Should().Be(19);

        repo.MarkCancelled(new[] { "l1" }, 1100, "test");
        card.ForProduct(pid).Total.Should().Be(19, "iptal onaylanana dek replika; gerçek 20, asla 18");
        repo.GetPendingStockDeltas(pid).Should().BeEmpty();
        repo.MarkSynced("l1", 1200, revision: 1, licenseId: Guid.NewGuid());
        card.ForProduct(pid).Total.Should().Be(19);
        Card(db, repo, pid, 20).ForProduct(pid).Total.Should().Be(20, "replika iptali getirdi");

        // Hiç onaylanmamış satışın iptali bugünkü gibi onaya dek bir eksik bekler.
        repo.Insert(Row("l2", pid, null));
        repo.MarkCancelled(new[] { "l2" }, 1300, "test");
        card.ForProduct(pid).Total.Should().Be(19);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IptalGeriAlIptal_KaliciCiftDusumYok(bool cevrimici)
    {
        var (db, repo) = Fx();
        using var _ = db;
        using var conn = db.Open();
        var pid = Guid.NewGuid().ToString("N");
        var license = Guid.NewGuid();
        repo.Insert(Row("l1", pid, null, syncedAt: 1000));
        var card = Card(db, repo, pid, 19);
        void Onay(long now)
        {
            if (cevrimici) repo.MarkSynced("l1", now, repo.GetById("l1")!.Revision, license);
        }

        repo.MarkCancelled(new[] { "l1" }, 1100, "test");
        Onay(1110);
        card.ForProduct(pid).Total.Should().Be(19);
        repo.Uncancel(new[] { "l1" });
        Onay(1120);
        card.ForProduct(pid).Total.Should().Be(18, "geri alma onaylanana dek gerçek 19'dan en çok bir eksik");
        repo.MarkCancelled(new[] { "l1" }, 1200, "test");
        Onay(1210);
        card.ForProduct(pid).Total.Should().Be(19);

        // Son iptal iletildi; uygun tur 20'yi getirdi ve beklemeyi kapattı (S23'ün kapanışı elle).
        repo.MarkSynced("l1", 1300, repo.GetById("l1")!.Revision, license);
        conn.Execute("UPDATE Label SET StockWaitLicenseId=NULL WHERE Id='l1'").Should().Be(1);
        Card(db, repo, pid, 20).ForProduct(pid).Total.Should().Be(20);
        repo.GetPendingStockDeltas(pid).Should().BeEmpty();

        // Kapanmış iptalin geri alınması tek düşüm.
        repo.Uncancel(new[] { "l1" });
        card.ForProduct(pid).Total.Should().Be(19);
    }

    [Fact]
    public void Ignores_other_products()
    {
        var (db, repo) = Fx();
        using var _ = db;

        var a = Guid.NewGuid().ToString("N");
        var b = Guid.NewGuid().ToString("N");
        repo.Insert(Row("l1", a, null));
        repo.Insert(Row("l2", b, null));

        repo.GetPendingStockDeltas(a).Should()
            .ContainSingle().Which.PendingCount.Should().Be(1);
    }

    [Fact]
    public void Returns_empty_when_nothing_pending()
    {
        var (db, repo) = Fx();
        using var _ = db;

        repo.GetPendingStockDeltas(Guid.NewGuid().ToString("N")).Should().BeEmpty();
    }

    // ── Damganın SyncedAt'ten ayrılması (göç 030) ─────────────────────────────
    //
    // SyncedAt bir OUTBOX bayrağı: "sunucudaki kopya bayat mı". Stokta sorulan
    // soru başka: "sunucu bu satırı defterine yazdı mı". İkisi yalnız STOK-İLGİLİ
    // alanlar değişince birlikte düşmeli; aşağıdaki dört test o ayrımı sabitliyor.

    [Fact]
    public void Printing_does_not_make_a_synced_label_pending_again()
    {
        var (db, repo) = Fx();
        using var _ = db;

        var pid = Guid.NewGuid().ToString("N");
        repo.Insert(Row("l1", pid, null));
        repo.MarkSynced("l1", 2000, revision: 0, licenseId: Guid.NewGuid());
        using var c = db.Open();
        c.Execute("UPDATE Label SET StockWaitLicenseId=NULL WHERE Id='l1'").Should().Be(1);

        repo.MarkPrinted(new[] { "l1" }, 2500);

        // Yazdırmak satırı push kuyruğuna geri alır (SyncedAt=NULL) ama stok
        // açısından hiçbir şey değişmedi — hareket sunucunun defterinde duruyor.
        // Bu satır bekleyen sayılırsa operatör kuyruğu yazdırdığı anda kart,
        // yazdırılan adet kadar EKSİK gösterir.
        repo.GetPendingStockDeltas(pid).Should().BeEmpty();
        repo.GetUnsynced().Should().ContainSingle().Which.Id.Should().Be("l1");
        repo.MarkSynced("l1", 3000, revision: 1, licenseId: Guid.NewGuid());
        repo.GetPendingStockDeltas(pid).Should().BeEmpty();
        c.ExecuteScalar<long>("SELECT StockSyncedAt FROM Label").Should().Be(2000);
    }

    [Fact]
    public void Price_edit_does_not_make_a_synced_label_pending_again()
    {
        var (db, repo) = Fx();
        using var _ = db;

        var pid = Guid.NewGuid().ToString("N");
        repo.Insert(Row("l1", pid, null));
        repo.MarkSynced("l1", 2000, revision: 0, licenseId: Guid.NewGuid());
        using var c = db.Open();
        c.Execute("UPDATE Label SET StockWaitLicenseId=NULL WHERE Id='l1'").Should().Be(1);

        repo.UpdatePrice("l1", 250m);

        repo.GetPendingStockDeltas(pid).Should().BeEmpty();
        repo.MarkSynced("l1", 3000, revision: 1, licenseId: Guid.NewGuid());
        repo.GetPendingStockDeltas(pid).Should().BeEmpty();
        c.ExecuteScalar<long>("SELECT StockSyncedAt FROM Label").Should().Be(2000);
    }

    [Fact]
    public void Uncancelling_a_synced_label_makes_it_pending_again()
    {
        var (db, repo) = Fx();
        using var _ = db;

        var pid = Guid.NewGuid().ToString("N");
        repo.Insert(Row("l1", pid, null));
        repo.MarkSynced("l1", 2000, revision: 0, licenseId: Guid.NewGuid());
        repo.MarkCancelled(new[] { "l1" }, 2100, "test");
        // İptal Revision'ı 1'e çıkardı; onay güncel revision ile geliyor.
        repo.MarkSynced("l1", 2200, revision: 1, licenseId: Guid.NewGuid());
        using var conn = db.Open();
        conn.Execute("UPDATE Label SET StockWaitLicenseId=NULL WHERE Id='l1'");
        repo.GetPendingStockDeltas(pid).Should().BeEmpty();

        repo.Uncancel(new[] { "l1" });

        // Burada damga DÜŞMELİ: CancelledAt stok-ilgili, sunucu hareketi
        // kaldırmıştı. Düşmezse satış bakiyeden hiç düşmez.
        repo.GetPendingStockDeltas(pid).Should()
            .ContainSingle().Which.PendingCount.Should().Be(1);
    }

    [Fact]
    public void Confirming_a_tentative_backup_makes_it_pending()
    {
        var (db, repo) = Fx();
        using var _ = db;

        var pid = Guid.NewGuid().ToString("N");
        repo.Insert(Row("l1", pid, null, tentative: true));
        repo.MarkSynced("l1", 2000, revision: 0, licenseId: Guid.NewGuid());   // sunucu geçici yedek gördü → hareket yok

        repo.ConfirmTentativeBackups(new[] { "l1" });

        // IsTentativeBackup da stok-ilgili: onaylanan yedek artık gerçek satış.
        repo.GetPendingStockDeltas(pid).Should()
            .ContainSingle().Which.PendingCount.Should().Be(1);
    }

    [Fact]
    public void Confirming_a_tentative_backup_puts_it_back_in_the_push_queue()
    {
        var (db, repo) = Fx();
        using var _ = db;

        var pid = Guid.NewGuid().ToString("N");
        repo.Insert(Row("l1", pid, null, tentative: true));
        repo.MarkSynced("l1", 2000, revision: 0, licenseId: Guid.NewGuid());

        repo.ConfirmTentativeBackups(new[] { "l1" });

        // Tek outbox SyncedAt: StockSyncedAt push kuyruğu değil, yerel gösterim
        // süzgeci. Onay yalnız StockSyncedAt'i düşürürse satır bir daha push
        // edilmez, sunucu yedeği ömür boyu "geçici" sanar ve StockLedgerReconciler
        // ona hiç hareket üretmez — satış sunucunun defterine hiç girmez.
        repo.GetUnsynced().Should().ContainSingle().Which.Id.Should().Be("l1");
    }
}
