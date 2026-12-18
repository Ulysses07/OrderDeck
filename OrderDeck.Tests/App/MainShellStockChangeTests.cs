using Dapper;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.Sync;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.App;

public sealed class MainShellStockChangeTests
{
    private static MainShellTestHarness.Harness Build(out SalesEditTestBed bed, out string productId,
        Action? beforeLabelConnection = null)
    {
        SalesEditTestBed? editor = null;
        var h = MainShellTestHarness.Build(licensed: false, beforeLabelConnection: beforeLabelConnection,
            labelEditor: (db, labels, stock) => (editor = new SalesEditTestBed(db, labels, stock)).Router);
        bed = editor!;
        bed.Online = false;
        bed.Server.Offline = true;
        productId = Guid.NewGuid().ToString("N");
        new CatalogReplicaRepository(h.Db).Replace(
            [new CatalogProduct(productId, null, "SK1", "SK1", "Ürün", 150m, null, null, null, null, null, null, 1)],
            [], [], [new CatalogBroadcastCode(productId, null, "A12", "A12", 1, 0)]);
        new StockBalanceRepository(h.Db).ApplyPage([new CatalogStockBalance(productId, null, 20)],
            new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()));
        h.Vm.ActiveCode = "A12";
        h.Vm.ProductCard.ProductLevelQuantity.Should().Be(20);
        return h;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AcikKart_Cevrimdisi_YedekVeGeriAl(bool yedek, bool hata)
    {
        using var h = Build(out var bed, out var pid);
        using var editor = bed;
        var session = h.Sessions.GetActive()!;
        var parent = h.Labels.Add(session.Id, MainShellTestHarness.ChatVm($"izleyici-{Guid.NewGuid():N}", "A12").Message,
            150m, "A12", productId: pid);
        var buyer = $"yedek-{Guid.NewGuid():N}";
        var id = yedek
            ? h.Labels.AddBackup(parent.Id, "instagram", buyer, buyer, null).Id
            : parent.Id;
        await bed.Router.CancelAsync([parent.Id], CancelReasonCodes.Customer);
        using var conn = h.Db.Open();
        // İptalin beklemesi kapanmış bir kart aç.
        conn.Execute("UPDATE Label SET SyncedAt=1100, StockSyncedAt=1100 WHERE Id=@Id", new { parent.Id });
        h.Vm.ActiveCode = "";
        h.Vm.ActiveCode = "A12";
        h.Vm.ProductCard.ProductLevelQuantity.Should().Be(20);

        var bildirilen = new List<int>();
        h.Stock.BalancesChanged += (_, _) => bildirilen.Add(h.Stock.ForProduct(pid).Total);
        Task Duzenle() => yedek ? bed.Router.ConfirmBackupAsync(id, null) : bed.Router.UncancelAsync([id]);
        if (hata)
        {
            conn.Execute("""
                CREATE TRIGGER YazmaHatasi AFTER UPDATE OF IsTentativeBackup, CancelledAt ON Label
                BEGIN SELECT RAISE(ABORT, 'Kayıt hatası'); END;
                """);
            await FluentActions.Awaiting(Duzenle).Should().ThrowAsync<SqliteException>();
            h.Vm.ProductCard.ProductLevelQuantity.Should().Be(20);
            bildirilen.Should().BeEmpty();
            bed.LabelRepo.GetPendingStockDeltas(pid).Should().BeEmpty();
            return;
        }

        await Duzenle();
        h.Vm.ProductCard.ProductLevelQuantity.Should().Be(19);
        await Duzenle();
        h.Vm.ProductCard.ProductLevelQuantity.Should().Be(19);
        bildirilen.Should().Equal(19);
        bed.LabelRepo.GetPendingStockDeltas(pid).Should().Equal(new PendingStockDelta(pid, null, 1));
        bed.HttpCount.Should().Be(0);
    }

    [Fact]
    public async Task AcikKart_StokOkumasiBozulursa_KaydedilmisSiparisKaybolmaz()
    {
        using var h = Build(out var bed, out var pid);
        using var editor = bed;
        using var conn = h.Db.Open();
        conn.Execute("ALTER TABLE CatalogStockBalance RENAME TO OkunamayanBakiye");

        await h.Vm.AddChatToQueueAsync(MainShellTestHarness.ChatVm($"izleyici-{Guid.NewGuid():N}", "A12"));

        bed.LabelRepo.GetPendingStockDeltas(pid).Should().Equal(new PendingStockDelta(pid, null, 1));
        h.Vm.PrintQueue.Should().ContainSingle();
        h.Dialogs.Shown.Should().NotContain(d => d.Message.Contains("Sipariş yazılmadı"));
        h.Vm.ProductCard.StockRefreshFailed.Should().BeTrue();
        h.Vm.ProductCard.ProductLevelQuantity.Should().Be(19, "son ham bakiye ve yeni satış");
        conn.Execute("ALTER TABLE OkunamayanBakiye RENAME TO CatalogStockBalance");
        await h.Vm.AddChatToQueueAsync(MainShellTestHarness.ChatVm($"izleyici-{Guid.NewGuid():N}", "A12"));
        h.Vm.ProductCard.StockRefreshFailed.Should().BeFalse();
        h.Vm.ProductCard.ProductLevelQuantity.Should().Be(18);
    }

    [Fact]
    public async Task YedekOnayi_ArayaGirenOnayinFiyatiniEzmez_IkinciBildirimUretmez()
    {
        Action? next = null;
        using var h = Build(out var bed, out var pid, () => Interlocked.Exchange(ref next, null)?.Invoke());
        using var editor = bed;
        var parent = h.Labels.Add(h.Sessions.GetActive()!.Id,
            MainShellTestHarness.ChatVm($"izleyici-{Guid.NewGuid():N}", "A12").Message, 150, "A12", productId: pid);
        var buyer = $"yedek-{Guid.NewGuid():N}";
        var id = h.Labels.AddBackup(parent.Id, "instagram", buyer, buyer, null).Id;
        var bildirilen = new List<int>();
        h.Stock.BalancesChanged += (_, _) => bildirilen.Add(h.Stock.ForProduct(pid).Total);

        // Dıştaki işlem yazma kilidini almadan hemen önce diğer bağlantı onayı tamamlıyor.
        next = () => h.Labels.ConfirmBackup(id, 110);
        await bed.Router.ConfirmBackupAsync(id, 120);

        bed.LabelRepo.GetById(id)!.Price.Should().Be(110);
        h.Vm.ProductCard.ProductLevelQuantity.Should().Be(18);
        bildirilen.Should().Equal(18);
    }

    [Fact]
    public async Task AcikKart_YerelSatis_TekBildirim()
    {
        using var h = Build(out var bed, out var pid);
        using var editor = bed;
        var bildirilen = new List<int>();
        h.Stock.BalancesChanged += (_, _) => bildirilen.Add(h.Stock.ForProduct(pid).Total);
        await h.Vm.AddChatToQueueAsync(MainShellTestHarness.ChatVm($"izleyici-{Guid.NewGuid():N}", "A12"));
        h.Vm.ProductCard.ProductLevelQuantity.Should().Be(19);
        bildirilen.Should().Equal(19);
    }

    [Fact]
    public async Task YerlesmisSatisIptal_KartIkiEksikGostermez()
    {
        using var h = Build(out var bed, out var pid);
        using var editor = bed;
        var session = h.Sessions.GetActive()!;
        var ids = Enumerable.Range(0, 2).Select(_ => h.Labels.Add(session.Id,
            MainShellTestHarness.ChatVm($"izleyici-{Guid.NewGuid():N}", "A12").Message,
            150m, "A12", productId: pid).Id).ToArray();
        // İki satış onaylandı, uygun tur beklemeyi kapattı ve replikayı 20'den 18'e indirdi.
        using var conn = h.Db.Open();
        conn.Execute("UPDATE Label SET SyncedAt=1000, StockSyncedAt=1000, StockWaitLicenseId=NULL");
        new StockBalanceRepository(h.Db).ApplyPage([new CatalogStockBalance(pid, null, 18)],
            new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid())).Should().BeTrue();
        h.Vm.ActiveCode = "";
        h.Vm.ActiveCode = "A12";
        h.Vm.ProductCard.ProductLevelQuantity.Should().Be(18);

        var bildirilen = new List<int>();
        h.Stock.BalancesChanged += (_, _) => bildirilen.Add(h.Stock.ForProduct(pid).Total);
        await bed.Router.CancelAsync(ids, CancelReasonCodes.Customer);
        await bed.Router.CancelAsync(ids, CancelReasonCodes.Customer);
        h.Vm.ProductCard.ProductLevelQuantity.Should().Be(18, "iptaller onaylanıp uygun tur 20'yi getirene dek replika");
        bed.LabelRepo.GetPendingStockDeltas(pid).Should().BeEmpty();
        bildirilen.Should().BeEmpty("görünen sayı değişmedi");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SunucuIptali_YerlesmisSatis_CiftDusumYok(bool komut)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            using var h = Build(out var bed, out var pid);
            using var editor = bed;
            bed.ModeOn();
            bed.Online = true;
            bed.Server.Offline = false;
            bed.FixedUnixNow = 1_760_010_000;
            var (_, _, order) = Task.Run(() => bed.RemoteLabelAsync(productId: Guid.Parse(pid)))
                .GetAwaiter().GetResult();
            var id = order.ToString("N");
            // Başka bilgisayarın satışı sunucuda düşüldü, replika 19.
            new StockBalanceRepository(h.Db).ApplyPage([new CatalogStockBalance(pid, null, 19)],
                new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid())).Should().BeTrue();
            h.Vm.ActiveCode = "";
            h.Vm.ActiveCode = "A12";
            h.Vm.ProductCard.ProductLevelQuantity.Should().Be(19);
            var bildirilen = new List<int>();
            h.Stock.BalancesChanged += (_, _) => bildirilen.Add(h.Stock.ForProduct(pid).Total);

            var pull = bed.CreatePull();
            if (komut)
                Task.Run(() => bed.Router.CancelAsync([id], CancelReasonCodes.Customer)).GetAwaiter().GetResult();
            else
            {
                bed.Server.MutateOrder(order, o => o with { CancelledAt = SalesEditTestBed.T0.AddHours(2) });
                Task.Run(() => pull.TourOnceAsync(CancellationToken.None)).GetAwaiter().GetResult();
            }
            ThemeTestHost.Pump();
            bed.Local(id).CancelledAt.Should().NotBeNull();
            h.Vm.ProductCard.ProductLevelQuantity.Should().Be(19, "gerçek 20; uygun tur gelene dek replika, asla 18");
            bed.LabelRepo.GetPendingStockDeltas(pid).Should().BeEmpty();
            bildirilen.Should().BeEmpty();
            using var conn = h.Db.Open();
            conn.QuerySingle<string?>("SELECT StockWaitLicenseId FROM Label WHERE Id=@id", new { id })
                .Should().Be(bed.Server.LicenseId.ToString("N"), "iptalin uygun turu beklenir");
        });
        Assert.True(error is null, error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AcikKart_SunucuDuzeltmesi_DispatcherdaBirKezYenilenir(bool komut)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            using var h = Build(out var bed, out var pid);
            using var editor = bed;
            bed.ModeOn();
            bed.Online = true;
            bed.Server.Offline = false;
            bed.FixedUnixNow = 1_760_010_000;
            var bildirilen = new List<int>();
            h.Stock.BalancesChanged += (_, _) => bildirilen.Add(h.Stock.ForProduct(pid).Total);
            // Başka bilgisayarın iptal edilmiş satışı: replikada düşümü yok (20).
            var order = bed.RemoteOrder(bed.RemoteSession(), bed.RemoteCustomer(), cancelled: true,
                productId: Guid.Parse(pid));
            Task.Run(bed.PullAsync).GetAwaiter().GetResult();
            var id = order.ToString("N");
            bed.Local(id).CancelledAt.Should().NotBeNull();
            bildirilen.Should().BeEmpty("ilk indirme ayrıca düşülmez");
            bed.LabelRepo.GetPendingStockDeltas(pid).Should().BeEmpty();

            var pull = bed.CreatePull();
            if (komut)
                Task.Run(() => bed.Router.UncancelAsync([id])).GetAwaiter().GetResult();
            else
            {
                bed.Server.MutateOrder(order, o => o with { CancelledAt = null, CancelReason = null });
                Task.Run(() => pull.TourOnceAsync(CancellationToken.None)).GetAwaiter().GetResult();
            }
            bed.Local(id).CancelledAt.Should().BeNull();
            h.Vm.ProductCard.ProductLevelQuantity.Should().Be(20, "bildirim henüz UI kuyruğunda");
            ThemeTestHost.Pump();
            h.Vm.ProductCard.ProductLevelQuantity.Should().Be(19);
            bildirilen.Should().Equal(19);

            var ilk = bed.FixedUnixNow;
            bed.FixedUnixNow += 300;
            Task.Run(() => pull.TourOnceAsync(CancellationToken.None)).GetAwaiter().GetResult();
            ThemeTestHost.Pump();
            bildirilen.Should().Equal(new[] { 19 }, "aynı değişikliğin akıştan tekrarı");
            using var conn = h.Db.Open();
            conn.QuerySingle<(long?, string)>("SELECT StockSyncedAt, StockWaitLicenseId FROM Label WHERE Id=@id", new { id })
                .Should().Be((ilk, bed.Server.LicenseId.ToString("N")));
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public void AcikKart_KesinRetVeYenidenKuyruk_YalnizDegisenDusumuBildirir()
    {
        using var h = Build(out var bed, out var pid);
        using var editor = bed;
        var bildirilen = new List<int>();
        h.Stock.BalancesChanged += (_, _) => bildirilen.Add(h.Stock.ForProduct(pid).Total);
        var label = h.Labels.Add(h.Sessions.GetActive()!.Id,
            MainShellTestHarness.ChatVm($"izleyici-{Guid.NewGuid():N}", "A12").Message, 150, "A12", productId: pid);
        var push = new SalesPushApply(h.Db, h.Stock);
        var ret = new LabelPushVerdict(label.Id, label.Revision, LabelPushVerdictKind.Rejected, [],
            "session-owned-elsewhere", null);
        push.Apply(ret, 1100, bed.Server.LicenseId);
        push.Apply(ret, 1200, bed.Server.LicenseId);
        bed.LabelRepo.HasUnsynced().Should().BeFalse();
        h.Vm.ProductCard.ProductLevelQuantity.Should().Be(20);
        bildirilen.Should().Equal(19, 20);
        using var conn = h.Db.Open();
        conn.QuerySingle<(long, string?)>("SELECT StockSyncedAt, StockWaitLicenseId FROM Label WHERE Id=@Id", new { label.Id })
            .Should().Be((1100L, null));

        var backfill = new SalesBackfillRepository(h.Db, h.Stock);
        backfill.Requeue(label.Id, [SalesPushUnits.Cancel], 1300);
        backfill.Requeue(label.Id, [SalesPushUnits.Cancel], 1400);
        h.Vm.ProductCard.ProductLevelQuantity.Should().Be(19);
        bildirilen.Should().Equal(19, 20, 19);
    }
}
