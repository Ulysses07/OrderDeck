using Dapper;
using FluentAssertions;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Storage;

public class SessionRepositoryTests
{
    [Fact]
    public void Insert_then_GetActive_returns_session_with_null_EndedAt()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new SessionRepository(db);

        var session = new StreamSession("s1", "Akşam Yayını", 1000, null,
            new[] { "instagram" }, null);
        repo.Insert(session);

        repo.GetActive().Should().NotBeNull();
        repo.GetActive()!.Id.Should().Be("s1");
    }

    [Fact]
    public void End_sets_EndedAt_and_GetActive_returns_null()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new SessionRepository(db);
        repo.Insert(new StreamSession("s1", null, 1000, null, new[] { "instagram" }, null));

        repo.End("s1", endedAt: 2000);

        repo.GetActive().Should().BeNull();
    }

    // §5.9 (W1): GetActive yalnız bu bilgisayarın yazdığı oturumu (Authority = 'local') görür. Savunma
    // katmanı: uzak oturum EndedAt NULL olarak inmez, başka bilgisayarın canlı yayını RemoteLiveSession'da
    // durur (M5). Yine de 'server' bir satır "aktif" sayılsaydı sohbet etiketi o oturuma yazılmaya
    // çalışılır, 049'un ABORT tetikleyicisi canlı yolu kırardı. Satır SQL ile kurulur: bu hâli yazan
    // devir yolu W2'de.
    [Fact]
    public void GetActive_ignores_an_open_session_with_server_authority()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new SessionRepository(db);
        repo.Insert(new StreamSession("yerel", null, 1000, null, new[] { "instagram" }, null));
        repo.Insert(new StreamSession("sunucu", null, 2000, null, new[] { "instagram" }, null));
        using (var c = db.Open())
            c.Execute("UPDATE StreamSession SET Authority = 'server' WHERE Id = 'sunucu'");

        repo.GetActive()!.Id.Should().Be("yerel",
            "daha yeni olsa da sunucunun yazdığı oturum bu bilgisayarın canlı yayını değil");

        repo.End("yerel", endedAt: 3000);

        repo.GetActive().Should().BeNull("açık kalan tek satır Authority = 'server'");
    }

    // Göç 049 (spec 2026-10-13 §3.2, §5.7): Origin ve OwnerMachineName okunur — rapor ve geçmiş ekranları başka
    // bilgisayarın yayınını makine adıyla gösterir. Yerel ekleme ikisini yazmaz ('local', boş).
    [Fact]
    public void Origin_ve_OwnerMachineName_okunur_yerel_eklemede_local_ve_bos()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new SessionRepository(db);
        repo.Insert(new StreamSession("yerel", null, 1000, 1500, new[] { "instagram" }, null));
        repo.Insert(new StreamSession("uzak", null, 2000, 2500, new[] { "tiktok" }, null));
        using (var c = db.Open())
            c.Execute("UPDATE StreamSession SET Origin = 'remote', Authority = 'server', OwnerMachineName = 'PC-B' WHERE Id = 'uzak'");

        var remote = repo.GetById("uzak")!;
        (remote.Origin, remote.OwnerMachineName).Should().Be((StreamSessionOrigin.Remote, "PC-B"));
        var local = repo.GetById("yerel")!;
        (local.Origin, local.OwnerMachineName).Should().Be((StreamSessionOrigin.Local, (string?)null));
        repo.GetAllEnded(limit: 10).Single(s => s.Id == "uzak").OwnerMachineName.Should().Be("PC-B");
    }

    [Fact]
    public void GetAllEnded_returns_only_ended_sessions_newest_first()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new SessionRepository(db);

        repo.Insert(new StreamSession("s1", null, 1000, EndedAt: 1500, new[] { "instagram" }, null));
        repo.Insert(new StreamSession("s2", null, 2000, EndedAt: null,  new[] { "instagram" }, null));
        repo.Insert(new StreamSession("s3", null, 3000, EndedAt: 3500, new[] { "tiktok" },    null));

        var ended = repo.GetAllEnded(limit: 10);

        ended.Should().HaveCount(2);
        ended[0].Id.Should().Be("s3");
        ended[1].Id.Should().Be("s1");
    }

    [Fact]
    public void GetLatestEnded_NoSessions_ReturnsNull()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new SessionRepository(db);
        repo.GetLatestEnded().Should().BeNull();
    }

    [Fact]
    public void GetLatestEnded_OnlyActiveSession_ReturnsNull()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new SessionRepository(db);
        repo.Insert(new StreamSession("s1", "Live", 1000, null, System.Array.Empty<string>(), null));
        repo.GetLatestEnded().Should().BeNull();
    }

    [Fact]
    public void GetLatestEnded_ReturnsMostRecentlyEndedByEndedAt()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new SessionRepository(db);
        repo.Insert(new StreamSession("s1", "Old", 100, null, System.Array.Empty<string>(), null));
        repo.End("s1", 200);
        repo.Insert(new StreamSession("s2", "New", 300, null, System.Array.Empty<string>(), null));
        repo.End("s2", 400);

        var latest = repo.GetLatestEnded();
        latest!.Id.Should().Be("s2");
        latest.EndedAt.Should().Be(400);
    }

    // Plan 2026-12-18 W02: sunucunun günlük yayın dışı oturumu (OffBroadcastDay dolu) "son yayın" değildir. Gece
    // 01:00'de biten yayından sonra o günün yayın dışı oturumu hem daha geç başlar (00:00) hem daha geç biter (ertesi
    // 00:00); bitiş ya da başlangıç sırası tek başına onu seçerdi. Satır SQL ile kurulur: bu hâli yazan akış uygulaması
    // W01'de (SalesFeedRepositoryTests.AkisOturumu_GunuSaklar_GetActiveGormez).
    [Fact]
    public void SonYayin_YayinDisiGunuSecmez()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new SessionRepository(db);
        var labels = new LabelRepository(db);
        var customers = new CustomerRepository(db);

        // 18.12 20:00 – 19.12 01:00 (TR) yayını.
        var yayinBasi = new DateTimeOffset(2026, 12, 18, 17, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var yayinSonu = new DateTimeOffset(2026, 12, 18, 22, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        // 19.12'nin yayın dışı oturumu: [19.12 00:00, 20.12 00:00) TR, 10:00'da açıldı.
        var gunBasi = new DateTimeOffset(2026, 12, 18, 21, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var gunSonu = new DateTimeOffset(2026, 12, 19, 21, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var acilis = new DateTimeOffset(2026, 12, 19, 7, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

        repo.Insert(new StreamSession("yayin", "Akşam yayını", yayinBasi, yayinSonu, new[] { "instagram" }, null));
        repo.Insert(new StreamSession("yayin-disi", "Yayın dışı satışlar — 19.12", gunBasi, gunSonu,
            System.Array.Empty<string>(), null));
        customers.Insert(Musteri("c-yayin", "@alici1"));
        customers.Insert(Musteri("c-yayin-disi", "@alici2"));
        labels.Insert(new Label("l-yayin", "yayin", "c-yayin", "instagram", "@alici1", "ürün", "A1", 100m,
            AddedAt: yayinBasi + 60, PrintedAt: yayinBasi + 120));
        labels.Insert(new Label("l-yayin-disi", "yayin-disi", "c-yayin-disi", "instagram", "@alici2", "ürün", "B1", 300m,
            AddedAt: acilis + 60, PrintedAt: acilis + 120));
        using (var c = db.Open())
            c.Execute(
                @"UPDATE StreamSession SET Origin = 'remote', Authority = 'server', ReleasedAt = @acilis,
                         OffBroadcastDay = '2026-12-19'
                  WHERE Id = 'yayin-disi'",
                new { acilis });

        repo.GetLatestEnded()!.Id.Should().Be("yayin", "yayın dışı gün daha geç bitse de son yayın değildir");
        repo.GetAllEnded(limit: 10).Select(s => s.Id).Should().Equal(new[] { "yayin" },
            "yayın geçmişi yalnız yayınları listeler");
        new CustomerService(customers, repo, labels, new SystemClock()).GetLastStreamShoppers()
            .Select(s => s.Id).Should().Equal(new[] { "c-yayin" }, "son yayının alıcıları yayın dışı günün alıcıları değildir");

        // Savunma katmanı (GetActive_ignores_an_open_session_with_server_authority gibi): açık ve 'local' görünen bir
        // satır gün taşısa bile bu bilgisayarın canlı yayını sayılmaz.
        repo.Insert(new StreamSession("acik-gun", null, acilis, null, System.Array.Empty<string>(), null));
        using (var c = db.Open())
            c.Execute("UPDATE StreamSession SET OffBroadcastDay = '2026-12-19' WHERE Id = 'acik-gun'");
        repo.GetActive().Should().BeNull("yayın dışı gün canlı yayın değildir");
    }

    private static Customer Musteri(string id, string username) =>
        new(id, "instagram", username, DisplayName: null, AvatarUrl: null,
            FirstSeenAt: 100, LastSeenAt: 100, IsBlacklisted: false,
            BlacklistReason: null, Notes: null, TotalLabelsPrinted: 0, TotalAmount: 0m,
            BlacklistedAt: null, Address: null, Phone: null);
}
