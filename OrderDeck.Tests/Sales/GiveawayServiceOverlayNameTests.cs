using System;
using System.Linq;
using FluentAssertions;
using Moq;
using OrderDeck.Core.Chat;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Sales;

/// <summary>
/// Çekiliş overlay'i izleyiciye açıktır. Kayıt formu, takma adı boş olan müşteri satırına Ad Soyad
/// yazar (<see cref="CustomerRepository.UpsertPersonFromIntake"/>) ve sohbet bunu sonradan
/// düzeltmez; overlay'e giden ad bu yüzden müşteri tablosundan değil, katılım anındaki sohbet
/// mesajından gelmelidir.
/// </summary>
public class GiveawayServiceOverlayNameTests
{
    private const string FormAdi = "Örnek Müşteri";

    private static (GiveawayService Svc, CustomerRepository Customers, InMemorySqlite Db, string SessionId) Fx()
    {
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();

        var clock = new Mock<IClock>();
        clock.Setup(c => c.UnixNow()).Returns(1000L);

        new SessionRepository(db).Insert(
            new StreamSession("s1", null, 100, null, new[] { "instagram", "tiktok", "youtube" }, null));

        var customers = new CustomerRepository(db);
        var customerSvc = new CustomerService(customers, new SessionRepository(db), new LabelRepository(db), clock.Object);
        var svc = new GiveawayService(new GiveawayRepository(db), customerSvc, new GiveawayDrawer(), clock.Object);
        return (svc, customers, db, "s1");
    }

    private static ChatMessage Msg(string platform, string username, string? displayName) =>
        new(Guid.NewGuid().ToString("N"), platform, null, username, displayName, null, "🌹", 1000,
            Array.Empty<string>());

    /// <summary>Form sohbetten önce işlendi: satır formdan açılır, takma ad Ad Soyad olur.</summary>
    private static void FormOnceGeldi(CustomerRepository customers, string platform, string username)
    {
        customers.UpsertPersonFromIntake(
            new (string, string, string?)[] { (platform, username, null) },
            fullName: FormAdi, address: "Adres 1", phone: null, email: null, tckn: null,
            whatsAppConsent: false, smsConsent: false,
            nowUnix: 500, formId: Guid.NewGuid(), submittedAtMs: 500_000);

        customers.FindByPlatformAndUsername(platform, username)!.DisplayName
            .Should().Be(FormAdi, "senaryonun ön koşulu: form takma ad alanına Ad Soyad yazdı");
    }

    private static GiveawayWinnersDrawnEvent Cek(GiveawayService svc, string giveawayId)
    {
        GiveawayWinnersDrawnEvent? drawn = null;
        svc.WinnersDrawn += e => drawn = e;
        svc.Draw(giveawayId);
        return drawn!;
    }

    [Fact]
    public void Formu_sohbetten_once_gelen_kazananin_overlay_adi_sohbet_adidir()
    {
        var (svc, customers, db, sid) = Fx();
        using var _ = db;
        FormOnceGeldi(customers, "instagram", "ornek_katilimci");
        var g = svc.Start(sid, "🌹", 60, 1, null, true);
        svc.AddParticipantFromChat(g.Id, Msg("instagram", "ornek_katilimci", "ornek_katilimci"));

        var drawn = Cek(svc, g.Id);

        drawn.Winners.Should().ContainSingle()
            .Which.DisplayName.Should().Be("ornek_katilimci");
    }

    [Fact]
    public void Animasyon_havuzundaki_kazanmayan_katilimcinin_adi_da_sohbet_adidir()
    {
        var (svc, customers, db, sid) = Fx();
        using var _ = db;
        FormOnceGeldi(customers, "instagram", "katilimci_bir");
        FormOnceGeldi(customers, "instagram", "katilimci_iki");
        var g = svc.Start(sid, "🌹", 60, 1, null, true);
        svc.AddParticipantFromChat(g.Id, Msg("instagram", "katilimci_bir", "katilimci_bir"));
        svc.AddParticipantFromChat(g.Id, Msg("instagram", "katilimci_iki", "katilimci_iki"));

        var drawn = Cek(svc, g.Id);

        drawn.AnimationPool.Select(p => p.DisplayName)
            .Should().BeEquivalentTo(new[] { "katilimci_bir", "katilimci_iki" });
    }

    [Fact]
    public void Sohbet_adi_bos_gelen_katilimcida_form_adi_yerine_bos_ad_gider()
    {
        // Overlay boş adda kullanıcı adına düşer (displayName || username).
        var (svc, customers, db, sid) = Fx();
        using var _ = db;
        FormOnceGeldi(customers, "tiktok", "ornek.katilimci");
        var g = svc.Start(sid, "🌹", 60, 1, null, true);
        svc.AddParticipantFromChat(g.Id, Msg("tiktok", "ornek.katilimci", displayName: null));

        var drawn = Cek(svc, g.Id);

        var kazanan = drawn.Winners.Should().ContainSingle().Subject;
        kazanan.DisplayName.Should().BeNull();
        kazanan.Username.Should().Be("ornek.katilimci");
    }

    [Fact]
    public void YouTube_katilimcisinda_kanal_kimligi_yerine_sohbet_adi_gider()
    {
        // Kullanıcı adı channelId'dir; overlay'in okunur adı göstermesi korunur.
        var (svc, _, db, sid) = Fx();
        using var _2 = db;
        var channelId = $"UC{Guid.NewGuid():N}";
        var g = svc.Start(sid, "🌹", 60, 1, null, true);
        svc.AddParticipantFromChat(g.Id, Msg("youtube", channelId, "@ornekkanal"));

        var drawn = Cek(svc, g.Id);

        drawn.Winners.Should().ContainSingle()
            .Which.DisplayName.Should().Be("@ornekkanal");
    }
}
