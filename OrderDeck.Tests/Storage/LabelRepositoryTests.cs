using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Shared.Sales;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

public class LabelRepositoryTests
{
    private static (InMemorySqlite Db, LabelRepository Repo, string SessionId, string CustomerId) Fx()
    {
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();

        new SessionRepository(db).Insert(
            new StreamSession("s1", null, 100, null, new[] { "instagram" }, null));
        new CustomerRepository(db).Insert(
            new Customer("c1", "instagram", "@a", null, null, 100, 100,
                false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));

        return (db, new LabelRepository(db), "s1", "c1");
    }

    private static Label MakeLabel(string id, string sessionId, string customerId,
        decimal price = 100m, long? printedAt = null) =>
        new(id, sessionId, customerId, "instagram", "@a", "Mavi XL aldım", "MAVI",
            price, AddedAt: 200, PrintedAt: printedAt);

    [Fact]
    public void Insert_then_GetUnprinted_returns_inserted_label()
    {
        var (db, repo, sid, cid) = Fx();
        using var _ = db;

        repo.Insert(MakeLabel("l1", sid, cid));

        var unprinted = repo.GetUnprintedBySession(sid);
        unprinted.Should().HaveCount(1);
        unprinted[0].MessageText.Should().Be("Mavi XL aldım");
    }

    // §5.5 (W1): kalıntı kuyruk yalnız bu bilgisayarda açılmış oturumlara (Origin = 'local') bakar.
    // Başka bilgisayarın basılmamış kuyruğu akışla inse de bu bilgisayara teklif edilmez; edilseydi aynı
    // satış iki yazıcıdan çıkabilirdi. Uzak oturum SQL ile kurulur: onu yazan akış W2'de.
    [Fact]
    public void GetUnprintedOutsideSession_excludes_labels_of_remote_sessions()
    {
        var (db, repo, sid, cid) = Fx();
        using var _ = db;
        var sessions = new SessionRepository(db);
        sessions.Insert(new StreamSession("eski-yerel", null, 50, 60, new[] { "instagram" }, null));
        sessions.Insert(new StreamSession("uzak", null, 70, 80, new[] { "instagram" }, null));
        repo.Insert(MakeLabel("yerel-kalinti", "eski-yerel", cid));
        repo.Insert(MakeLabel("uzak-kalinti", "uzak", cid));
        repo.Insert(MakeLabel("aktif", sid, cid));
        using (var c = db.Open())
            Dapper.SqlMapper.Execute(c,
                "UPDATE StreamSession SET Origin = 'remote', Authority = 'server' WHERE Id = 'uzak'");

        repo.GetUnprintedOutsideSession(sid).Select(l => l.Id).Should().Equal(
            new[] { "yerel-kalinti" }, "uzak oturumun etiketi de aktif oturumunki de kalıntı değil");
    }

    // Plan 2026-12-18 W03: "Basılmamış yayın dışı etiketler" listesi ve sayacı. Günlük yayın dışı oturum sunucuda doğar
    // ve akışla iner (Origin = 'remote', Authority = 'server', OffBroadcastDay dolu). Etiketler oturum yerelken yazılır,
    // sonra oturum SQL ile sunucu otoritesine çevrilir: sunucu oturumuna yerel yazımı tetikleyici reddeder.
    [Fact]
    public void BasilmamisYayinDisi_BekleyenKomutOrtusuHaric()
    {
        var (db, repo, sid, cid) = Fx();
        using var _ = db;
        var sessions = new SessionRepository(db);
        sessions.Insert(new StreamSession("gun-19", "Yayın dışı satışlar — 19.12", 1_000, 2_000,
            System.Array.Empty<string>(), null));
        sessions.Insert(new StreamSession("gun-18", "Yayın dışı satışlar — 18.12", 500, 1_000,
            System.Array.Empty<string>(), null));
        sessions.Insert(new StreamSession("uzak-yayin", null, 300, 400, new[] { "instagram" }, null));

        // Gün sırası AddedAt sırasından önce gelir: 18.12'nin satırı 19.12'ninkilerden geç eklenmiş görünse de önde.
        repo.Insert(MakeLabel("g18-a", "gun-18", cid) with { AddedAt = 900 });
        repo.Insert(MakeLabel("g19-b", "gun-19", cid) with { AddedAt = 400 });
        repo.Insert(MakeLabel("g19-a", "gun-19", cid) with { AddedAt = 300 });
        repo.Insert(MakeLabel("g19-basili", "gun-19", cid, printedAt: 350) with { AddedAt = 310 });
        repo.Insert(MakeLabel("g19-iptal", "gun-19", cid) with { AddedAt = 320 });
        repo.Insert(MakeLabel("g19-yedek", "gun-19", cid) with
        {
            AddedAt = 330, ParentLabelId = "g19-a", IsTentativeBackup = true
        });
        repo.Insert(MakeLabel("g19-ortulu", "gun-19", cid) with { AddedAt = 340 });
        repo.Insert(MakeLabel("yayin", sid, cid) with { AddedAt = 200 });
        repo.Insert(MakeLabel("uzak-yayin-satiri", "uzak-yayin", cid) with { AddedAt = 350 });
        repo.MarkCancelled(new[] { "g19-iptal" }, cancelledAt: 360, reason: "test");
        using (var c = db.Open())
        {
            Dapper.SqlMapper.Execute(c,
                @"UPDATE StreamSession SET Origin = 'remote', Authority = 'server', ReleasedAt = StartedAt,
                         OffBroadcastDay = CASE Id WHEN 'gun-18' THEN '2026-12-18' ELSE '2026-12-19' END
                  WHERE Id IN ('gun-18', 'gun-19')");
            Dapper.SqlMapper.Execute(c,
                "UPDATE StreamSession SET Origin = 'remote', Authority = 'server' WHERE Id = 'uzak-yayin'");
        }

        repo.GetUnprintedOffBroadcast().Select(l => l.Id).Should().Equal(
            new[] { "g18-a", "g19-a", "g19-ortulu", "g19-b" }, "örtü henüz yok");

        using (var c = db.Open())
            Dapper.SqlMapper.Execute(c, "UPDATE SalesSyncState SET Mode = 1 WHERE Id = 1");
        new PendingSalesCommandRepository(db).Enqueue(System.Guid.NewGuid().ToString("N"),
            PendingSalesCommandKinds.MarkPrinted, "{}", new[] { "g19-ortulu" }, createdAt: 700).Should().BeTrue();

        var list = repo.GetUnprintedOffBroadcast();
        list.Select(l => l.Id).Should().Equal(new[] { "g18-a", "g19-a", "g19-b" },
            "basılmış, iptalli, geçici yedek, yayın oturumundaki ve bekleyen komutun örttüğü satır listede yok");
        repo.CountUnprintedOffBroadcast().Should().Be(list.Count, "sayaç listeyle aynı kuralı sayar");
    }

    // W03 incelemesi: tek add-sale komutunun satırları sunucunun aynı anını taşır (AddedAt eşit). Eşitlikte sıra
    // tanımsız kalsaydı liste her yeniden okumada satırların yerini değiştirebilirdi; kimlik sırası her okumada ve her
    // bilgisayarda aynıdır (kimlikler sunucudan iner).
    [Fact]
    public void BasilmamisYayinDisi_AyniAnEklenenler_KimlikSirasiyla()
    {
        var (db, repo, _, cid) = Fx();
        using var conn = db;
        new SessionRepository(db).Insert(new StreamSession("gun-19", "Yayın dışı satışlar — 19.12", 1_000, 2_000,
            System.Array.Empty<string>(), null));
        foreach (var id in new[] { "g19-c", "g19-a", "g19-b" })
            repo.Insert(MakeLabel(id, "gun-19", cid) with { AddedAt = 300 });
        using (var c = db.Open())
            Dapper.SqlMapper.Execute(c,
                @"UPDATE StreamSession SET Origin = 'remote', Authority = 'server', ReleasedAt = StartedAt,
                         OffBroadcastDay = '2026-12-19'
                  WHERE Id = 'gun-19'");

        repo.GetUnprintedOffBroadcast().Select(l => l.Id).Should().Equal(
            new[] { "g19-a", "g19-b", "g19-c" }, "aynı gün ve aynı AddedAt'te kimlik sırası (eklenme sırası değil)");
    }

    // N07: Delete_removes_label_from_unprinted testi kaldırıldı — LabelRepository.Delete
    // kasıtlı olarak silindi (fiziksel DELETE mezar taşını yok eder, bkz. LabelRepository).

    [Fact]
    public void MarkPrinted_excludes_from_unprinted_and_sets_PrintedAt()
    {
        var (db, repo, sid, cid) = Fx();
        using var _ = db;
        repo.Insert(MakeLabel("l1", sid, cid));

        repo.MarkPrinted(new[] { "l1" }, printedAt: 999);

        repo.GetUnprintedBySession(sid).Should().BeEmpty();
        var totals = repo.GetSessionTotals(sid);
        totals.PrintedCount.Should().Be(1);
    }

    [Fact]
    public void GetSessionTotals_aggregates_printed_only()
    {
        var (db, repo, sid, cid) = Fx();
        using var _ = db;
        repo.Insert(MakeLabel("l1", sid, cid, price: 100m, printedAt: 500));
        repo.Insert(MakeLabel("l2", sid, cid, price: 150m, printedAt: 600));
        repo.Insert(MakeLabel("l3", sid, cid, price: 200m, printedAt: null));

        var t = repo.GetSessionTotals(sid);

        t.PrintedCount.Should().Be(2);
        t.TotalAmount.Should().Be(250m);
        t.UniqueCustomers.Should().Be(1);
    }

    [Fact]
    public void GetTopCustomersBySession_orders_by_amount_desc()
    {
        var (db, repo, sid, _) = Fx();
        using var _2 = db;

        var customers = new CustomerRepository(db);
        customers.Insert(new Customer("c2", "instagram", "@b", null, null,
            100, 100, false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));
        customers.Insert(new Customer("c3", "instagram", "@c", null, null,
            100, 100, false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));

        repo.Insert(MakeLabel("l1", sid, "c1", price: 100m, printedAt: 500));
        repo.Insert(MakeLabel("l2", sid, "c1", price: 100m, printedAt: 500));
        repo.Insert(MakeLabel("l3", sid, "c2", price: 500m, printedAt: 500));
        repo.Insert(MakeLabel("l4", sid, "c3", price: 50m,  printedAt: 500));

        var top = repo.GetTopCustomersBySession(sid, limit: 5);

        top.Should().HaveCount(3);
        top[0].Username.Should().Be("@b");
        top[0].LabelCount.Should().Be(1);
        top[0].TotalAmount.Should().Be(500m);
        top[1].Username.Should().Be("@a");
        top[1].LabelCount.Should().Be(2);
    }

    [Fact]
    public void GetTopCustomersBySession_Display_uses_DisplayName_else_Username()
    {
        var (db, repo, sid, _) = Fx(); // c1: instagram "@a", DisplayName null
        using var _2 = db;

        // YouTube müşterisi: Username = channel id, DisplayName = okunur ad.
        new CustomerRepository(db).Insert(new Customer("cyt", "youtube", "UCchannelid", "Örnek Müşteri", null,
            100, 100, false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));
        repo.Insert(MakeLabel("l1", sid, "c1", price: 100m, printedAt: 500));
        repo.Insert(new Label("ly", sid, "cyt", "youtube", "UCchannelid", "kod 5", "5", 300m,
            AddedAt: 200, PrintedAt: 500));

        var top = repo.GetTopCustomersBySession(sid, int.MaxValue);

        var yt = top.Single(t => t.Username == "UCchannelid");
        yt.DisplayName.Should().Be("Örnek Müşteri");
        yt.Display.Should().Be("Örnek Müşteri"); // channel id değil, okunur ad

        var ig = top.Single(t => t.Username == "@a");
        ig.DisplayName.Should().BeNull();
        ig.Display.Should().Be("@a"); // DisplayName yoksa Username'e düşer
    }

    [Fact]
    public void GetTopCustomersBySession_Display_never_shows_a_channel_id()
    {
        var (db, repo, sid, _) = Fx();
        using var _2 = db;

        // Kanal kimlikli iki müşteri, görünen adları yok: biri formdan Ad Soyad taşıyor, öbürü hiçbir şey.
        var named = "UC" + new string('x', 18) + "Zq_7";
        var bare = "UC" + new string('x', 18) + "k9Lm";
        var customers = new CustomerRepository(db);
        customers.Insert(new Customer("cn", "youtube", named, null, null,
            100, 100, false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null,
            FullName: "Örnek Müşteri"));
        customers.Insert(new Customer("cb", "youtube", bare, "", null,
            100, 100, false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));
        repo.Insert(new Label("ln", sid, "cn", "youtube", named, "kod 5", "5", 300m, AddedAt: 200, PrintedAt: 500));
        repo.Insert(new Label("lb", sid, "cb", "youtube", bare, "kod 6", "6", 200m, AddedAt: 200, PrintedAt: 500));

        var top = repo.GetTopCustomersBySession(sid, int.MaxValue);

        top.Single(t => t.Username == named).Display.Should().Be("Örnek Müşteri"); // Ad Soyad müşteri kaydından okunur
        top.Single(t => t.Username == bare).Display.Should().Be("YouTube …k9Lm");
        top.Select(t => t.Display).Should().NotContain(new[] { named, bare });
    }

    [Fact]
    public void GetTopCustomersBySession_with_MaxValue_returns_all_buyers_not_just_top10()
    {
        var (db, repo, sid, _) = Fx(); // c1 hazır
        using var _2 = db;

        var customers = new CustomerRepository(db);
        for (int i = 2; i <= 15; i++)
            customers.Insert(new Customer($"c{i}", "instagram", $"@u{i}", null, null,
                100, 100, false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));
        for (int i = 1; i <= 15; i++)
            repo.Insert(MakeLabel($"l{i}", sid, i == 1 ? "c1" : $"c{i}", price: 10m * i, printedAt: 500));

        var top = repo.GetTopCustomersBySession(sid, int.MaxValue);

        top.Should().HaveCount(15); // top-10 değil, o yayında alan herkes
    }

    private static LabelFacts Facts(Label l) => new(l.Id, l.Code, l.Price, l.PrintedAt is not null,
        l.CancelledAt is not null, l.IsTentativeBackup, l.IsShippingFee, l.ShipmentId);

    // W3 (spec 2026-10-13 §6.1 "para yolları sayacı okumaz", §6.4 istemci adım 2): ödeme tutarı kişinin bütün
    // üyelerinin etiketlerinden okunur; toplama giren Id'ler (begin'in orderIds'i) birlikte döner. Küme
    // LabelRules.Contribution kümesidir — sunucu toplamı (f) da onu sayar. Kargo ücreti satırı dahildir.
    [Fact]
    public void GetPrintedTotal_uyeler_arasi_toplam_ve_Id_kumesi_Contribution_kumesi()
    {
        var (db, repo, sid, _) = Fx(); // c1 hazır
        using var _2 = db;
        var customers = new CustomerRepository(db);
        foreach (var id in new[] { "c2", "c3" })
            customers.Insert(new Customer(id, "instagram", "@" + id, null, null,
                100, 100, false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));
        new SessionRepository(db).Insert(
            new StreamSession("s2", null, 300, null, new[] { "instagram" }, null));

        repo.Insert(MakeLabel("l1", sid, "c1", price: 100m, printedAt: 500));
        repo.Insert(MakeLabel("l2", "s2", "c2", price: 40m, printedAt: 700));                                   // öbür üye, başka yayın
        repo.Insert(MakeLabel("l3", sid, "c2", price: 25m, printedAt: 500) with { IsShippingFee = true });     // kargo ücreti satırı
        repo.Insert(MakeLabel("l4", sid, "c1", price: 7m, printedAt: null));                                   // basılmadı
        repo.Insert(MakeLabel("l5", "s2", "c1", price: 11m, printedAt: 700));                                  // iptal (aşağıda)
        repo.Insert(MakeLabel("l6", sid, "c2", price: 13m, printedAt: 500) with { IsTentativeBackup = true }); // geçici yedek
        repo.Insert(MakeLabel("l7", sid, "c3", price: 60m, printedAt: 500));                                   // üye değil
        repo.MarkCancelled(new[] { "l5" }, cancelledAt: 800, reason: "iptal");
        var members = new[] { "c1", "c2" };

        var contributing = repo.GetByIds(new[] { "l1", "l2", "l3", "l4", "l5", "l6", "l7" })
            .Where(l => members.Contains(l.CustomerId) && LabelRules.Contribution(Facts(l)).Count == 1)
            .ToList();
        contributing.Select(l => l.Id).Should().BeEquivalentTo(new[] { "l1", "l2", "l3" }, "ön koşul");

        var total = repo.GetPrintedTotal(members);

        total.LabelIds.Should().BeEquivalentTo(contributing.Select(l => l.Id),
            "basılmamış, iptal edilmiş, geçici yedek ve üye olmayanın etiketi kümeye girmez");
        total.Total.Should().Be(contributing.Sum(l => LabelRules.Contribution(Facts(l)).Amount))
            .And.Be(165m, "bütün yayınlar, iki üye, kargo ücreti satırı dahil");

        // Oturum süzgeci: yalnız o yayının etiketleri (yayın kapsamı).
        var s1 = repo.GetPrintedTotal(members, sid);
        s1.LabelIds.Should().BeEquivalentTo(new[] { "l1", "l3" });
        s1.Total.Should().Be(125m);
        var s2 = repo.GetPrintedTotal(members, "s2");
        s2.LabelIds.Should().Equal("l2");
        s2.Total.Should().Be(40m);

        var unknown = repo.GetPrintedTotal(new[] { "yok" });
        unknown.Total.Should().Be(0m);
        unknown.LabelIds.Should().BeEmpty();
        var none = repo.GetPrintedTotal(Array.Empty<string>(), sid);
        none.Total.Should().Be(0m);
        none.LabelIds.Should().BeEmpty();
    }

    // U12 (Bölüm C): ödeme akışı liste/rapor tutarını kiraladığı güncel Id için bununla yeniden
    // okur — tanım raporun müşteri satırıyla birebir aynı olmalı.
    [Fact]
    public void GetPrintedTotal_oturum_suzgeciyle_raporun_musteri_toplamiyla_ayni_tanimi_kullanir()
    {
        var (db, repo, sid, _) = Fx(); // c1 hazır
        using var _2 = db;
        new CustomerRepository(db).Insert(new Customer("c2", "instagram", "@b", null, null,
            100, 100, false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));
        new SessionRepository(db).Insert(
            new StreamSession("s2", null, 300, null, new[] { "instagram" }, null));

        repo.Insert(MakeLabel("l1", sid, "c1", price: 100m, printedAt: 500));
        repo.Insert(MakeLabel("l2", sid, "c1", price: 40m, printedAt: 500));
        repo.Insert(MakeLabel("l3", sid, "c1", price: 7m, printedAt: null));                                   // basılmadı
        repo.Insert(MakeLabel("l4", sid, "c1", price: 11m, printedAt: 500));                                   // iptal (aşağıda)
        repo.Insert(MakeLabel("l5", sid, "c1", price: 13m, printedAt: 500) with { IsTentativeBackup = true }); // yedek
        repo.Insert(MakeLabel("l6", "s2", "c1", price: 17m, printedAt: 500));                                  // başka yayın
        repo.Insert(MakeLabel("l7", sid, "c2", price: 60m, printedAt: 500));
        repo.MarkCancelled(new[] { "l4" }, cancelledAt: 600, reason: "iptal");

        repo.GetPrintedTotal(new[] { "c1" }, sid).Total.Should().Be(140m,
            "basılmamış, iptal edilmiş, yedek ve başka yayının etiketi sayılmaz");
        repo.GetPrintedTotal(new[] { "c2" }, sid).Total.Should().Be(60m);
        repo.GetPrintedTotal(new[] { "c1", "c2" }, sid).Total.Should().Be(200m, "çok Id: toplamları");
        repo.GetPrintedTotal(new[] { "yok" }, sid).Total.Should().Be(0m);
        repo.GetPrintedTotal(Array.Empty<string>(), sid).Total.Should().Be(0m);

        // Raporun satırlarıyla aynı tanım: müşteri başına ve toplamda birebir.
        var top = repo.GetTopCustomersBySession(sid, int.MaxValue);
        top.Select(t => t.CustomerId).Should().BeEquivalentTo(new[] { "c1", "c2" });
        foreach (var t in top)
            repo.GetPrintedTotal(new[] { t.CustomerId! }, sid).Total.Should().Be(t.TotalAmount);
        repo.GetPrintedTotal(top.Select(t => t.CustomerId!).ToList(), sid).Total
            .Should().Be(top.Sum(t => t.TotalAmount));
    }

    // Sahip kararı 3: ödeme isteği kişinin yayın toplamını ister; satır kendi tutarının yanında kişi
    // toplamını gösterir. Toplam GetPrintedTotal(kişinin üyeleri, yayın) ile aynı, limitten bağımsız.
    [Fact]
    public void GetTopCustomersBySession_gruplu_kisinin_satirlari_kisi_toplamini_tasir()
    {
        var (db, repo, sid, _) = Fx(); // c1 hazır, grupsuz
        using var _2 = db;
        var customers = new CustomerRepository(db);
        foreach (var (id, platform) in new[] { ("ca", "instagram"), ("cb", "tiktok"), ("cc", "youtube") })
            customers.Insert(new Customer(id, platform, "@" + id, null, null,
                100, 100, false, null, null, 0, 0m, BlacklistedAt: null, Address: null, Phone: null));
        var group = customers.MergeIntoGroup(new[] { "ca", "cb", "cc" });

        repo.Insert(MakeLabel("l1", sid, "ca", price: 100m, printedAt: 500));
        repo.Insert(MakeLabel("l2", sid, "cb", price: 200m, printedAt: 500));
        repo.Insert(MakeLabel("l3", sid, "c1", price: 150m, printedAt: 500));
        // cc bu yayında almadı: satırı yok, kişi toplamına katkısı 0.

        var top = repo.GetTopCustomersBySession(sid, int.MaxValue);

        top.Single(t => t.CustomerId == "ca").PersonTotalAmount.Should().Be(300m);
        top.Single(t => t.CustomerId == "cb").PersonTotalAmount.Should().Be(300m);
        top.Single(t => t.CustomerId == "c1").PersonTotalAmount.Should().BeNull("tek satırlı kişi — tutar zaten satırınki");
        repo.GetPrintedTotal(customers.CompleteGroups(new[] { customers.GetById("ca")! })
                .Select(c => c.Id).ToList(), sid).Total
            .Should().Be(300m, "rapor ile ödeme akışı aynı kişi toplamını görür");

        // Limit kişi toplamını kesmez: ilk satır (200) kişinin 100'lük satırı listede olmasa da 300 der.
        repo.GetTopCustomersBySession(sid, 1).Should().ContainSingle()
            .Which.PersonTotalAmount.Should().Be(300m);
        group.Should().NotBeNull();
    }

    [Fact]
    public void GetByCustomer_returns_labels_ordered_by_recent_for_only_that_customer()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        new SessionRepository(db).Insert(
            new StreamSession("s1", null, 100, null, new[] { "instagram" }, null));
        var customerRepo = new CustomerRepository(db);
        customerRepo.Insert(new Customer("c-A", "instagram", "@ali",  null, null, 100, 100,
            false, null, null, 0, 0m, null, null, null));
        customerRepo.Insert(new Customer("c-B", "instagram", "@veli", null, null, 100, 100,
            false, null, null, 0, 0m, null, null, null));
        var repo = new LabelRepository(db);

        repo.Insert(new Label("l1", "s1", "c-A", "instagram", "@ali",  "kazak", "K01", 100m, AddedAt: 100, PrintedAt: 110));
        repo.Insert(new Label("l2", "s1", "c-A", "instagram", "@ali",  "ceket", "C02", 250m, AddedAt: 200, PrintedAt: null));
        repo.Insert(new Label("l3", "s1", "c-B", "instagram", "@veli", "etek",  null,  150m, AddedAt: 150, PrintedAt: 160));

        var rows = repo.GetByPerson(customerRepo.GetPerson("c-A"));
        rows.Should().HaveCount(2);
        rows[0].Id.Should().Be("l2");
        rows[0].IsPrinted.Should().BeFalse();
        rows[1].Id.Should().Be("l1");
        rows[1].IsPrinted.Should().BeTrue();

        repo.GetByPerson(customerRepo.GetPerson("c-X")).Should().BeEmpty();
    }

    [Fact]
    public void Katalog_kimlikleri_gidip_geliyor()
    {
        var (db, repo, sid, cid) = Fx();
        using var _ = db;

        repo.Insert(MakeLabel("l1", sid, cid) with
        {
            ProductId = "p1",
            ProductVariantId = "v2"
        });

        var back = repo.GetById("l1");
        back!.ProductId.Should().Be("p1");
        back.ProductVariantId.Should().Be("v2");
    }

    [Fact]
    public void Katalog_kimlikleri_opsiyonel()
    {
        // Bilinmeyen kod / katalog dışı satış: satır yine yazılır, sadece
        // stok hareketi doğmaz (kabul kriteri 10).
        var (db, repo, sid, cid) = Fx();
        using var _ = db;

        repo.Insert(MakeLabel("l1", sid, cid));

        var back = repo.GetById("l1");
        back!.ProductId.Should().BeNull();
        back.ProductVariantId.Should().BeNull();
    }

    [Fact]
    public void GetServerVersions_bilinen_surumu_bilinmeyeni_null_yereldeki_olmayani_hic_dondurmez()
    {
        // Spec 2026-10-13 §4.6 adım 4 (W2-04): satış komutunun beklenen sürümü etiketin ServerVersion'ından.
        var (db, repo, sid, cid) = Fx();
        using var _ = db;
        repo.Insert(MakeLabel("l1", sid, cid));
        repo.Insert(MakeLabel("l2", sid, cid));
        using (var conn = db.Open())
            Dapper.SqlMapper.Execute(conn, "UPDATE Label SET ServerVersion = 7 WHERE Id = 'l1'");

        var versions = repo.GetServerVersions(["l1", "l2", "yok", "l1"]);

        versions.Should().HaveCount(2);
        versions["l1"].Should().Be(7);
        versions["l2"].Should().BeNull("sunucunun sürümü hiç bilinmedi");
        versions.ContainsKey("yok").Should().BeFalse();
        repo.GetServerVersions([]).Should().BeEmpty();
    }
}
