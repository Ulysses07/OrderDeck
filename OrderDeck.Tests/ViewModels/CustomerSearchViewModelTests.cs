using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using OrderDeck.App.Services;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Tests.Fakes;
using OrderDeck.Tests.TestHelpers;
using Moq;
using Xunit;

namespace OrderDeck.Tests.ViewModels;

public class CustomerSearchViewModelTests
{
    private static (
        InMemorySqlite db,
        CustomerRepository customers,
        SessionRepository sessions,
        LabelRepository labels,
        FakeUrlLauncher launcher,
        FakeDialogService dialogs,
        InMemoryPaymentJobStore jobs,
        string settingsPath,
        CustomerSearchViewModel sut
    // cloudApiInProgress: true ise Cloud API açık ve sunucu her gönderime
    // "in_progress" diyor — sonucu bilinmeyen gönderim senaryosu.
    ) Setup(bool cloudApiInProgress = false)
    {
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();

        var customers = new CustomerRepository(db);
        var sessions = new SessionRepository(db);
        var labels = new LabelRepository(db);
        var clock = Mock.Of<IClock>(c => c.UnixNow() == 1L);
        var customerService = new CustomerService(customers, sessions, labels, clock);
        var launcher = new FakeUrlLauncher();
        var settingsPath = Path.Combine(Path.GetTempPath(), $"orderdeck-csvm-{Guid.NewGuid():N}.json");
        var settingsStore = new SettingsStore(settingsPath);
        var settings = new AppSettings();
        settings.Payment.UseCloudApi = cloudApiInProgress;
        settingsStore.Save(settings);
        var (api, licenseProvider) = cloudApiInProgress
            ? PaymentRequestServiceTestHelpers.InProgressCloudApiClient()
            : (PaymentRequestServiceTestHelpers.StubApiClient(),
               (OrderDeck.App.Services.Sync.ICurrentLicenseProvider)
                   new PaymentRequestServiceTestHelpers.NullLicenseProvider());
        var jobs = new InMemoryPaymentJobStore();
        var paymentService = new PaymentRequestService(settingsStore, new WhatsAppMessageBuilder(), launcher,
            api, licenseProvider, jobs, LocalShipping.Of(settingsStore));
        var dialogs = new FakeDialogService();
        var sut = new CustomerSearchViewModel(customers, customerService, sessions, labels, paymentService, dialogs);
        return (db, customers, sessions, labels, launcher, dialogs, jobs, settingsPath, sut);
    }

    [Fact]
    public void LastStreamShoppersOnly_True_UsesGetLastStreamShoppersSource()
    {
        var (db, customers, sessions, labels, _, _, _, path, sut) = Setup();
        try
        {
            using var _db = db;
            var alice = new Customer("c1", "twitch", "alice", "Alice", null,
                100, 100, false, null, null, 0, 0m, null, null, TestPhone.NewE164());
            customers.Insert(alice);
            sessions.Insert(new StreamSession("s1", "Live", 100, null, Array.Empty<string>(), null));
            labels.Insert(new Label("l1", "s1", "c1", "twitch", "alice", "Apple", null, 50m, 110, 120));
            sessions.End("s1", 200);

            sut.LastStreamShoppersOnly = true;

            sut.Results.Should().HaveCount(1);
            sut.Results[0].Primary.Username.Should().Be("alice");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    // R3-03: Arama önce Search(limit:50) çekip SONRA platform süzgecini
    // uyguluyordu — süzgece uyan kayıt ilk 50 genel eşleşmenin dışındaysa
    // sonuç YANLIŞ olarak boş dönüyordu. Süzgeç limit'ten ÖNCE çalışmalı.
    [Fact]
    public void Search_PlatformFilter_LimitinDisindakiEslesmeyiBulur()
    {
        var (db, customers, _, _, _, _, _, path, sut) = Setup();
        try
        {
            using var _db = db;
            // 50 tiktok kaydı sorguya uyuyor ve hepsi daha yeni (LastSeenAt
            // yüksek) → genel eşleşmenin ilk 50'sini dolduruyorlar.
            for (var i = 0; i < 50; i++)
            {
                customers.Insert(new Customer($"t{i:D2}", "tiktok", $"elma{i:D2}", null, null,
                    1000 + i, 1000 + i, false, null, null, 0, 0m, null, null, null));
            }
            // Aranan kayıt: youtube'da, daha eski → ilk 50'nin dışında.
            customers.Insert(new Customer("y1", "youtube", "elma_gercek", "Elma Gerçek", null,
                10, 10, false, null, null, 0, 0m, null, null, TestPhone.NewE164()));

            sut.PlatformFilter = "youtube";
            sut.Query = "elma";

            sut.Results.Should().ContainSingle()
                .Which.Primary.Username.Should().Be("elma_gercek");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void Search_RegisteredOnly_LimitinDisindakiKayitliMusteriyiBulur()
    {
        var (db, customers, _, _, _, _, _, path, sut) = Setup();
        try
        {
            using var _db = db;
            // 50 telefonsuz kayıt sorguya uyuyor ve daha yeni.
            for (var i = 0; i < 50; i++)
            {
                customers.Insert(new Customer($"t{i:D2}", "tiktok", $"elma{i:D2}", null, null,
                    1000 + i, 1000 + i, false, null, null, 0, 0m, null, null, null));
            }
            // Tek kayıtlı (telefonlu) müşteri en eski → ilk 50'nin dışında.
            customers.Insert(new Customer("y1", "youtube", "elma_gercek", "Elma Gerçek", null,
                10, 10, false, null, null, 0, 0m, null, null, TestPhone.NewE164()));

            sut.RegisteredOnly = true;
            sut.Query = "elma";

            sut.Results.Should().ContainSingle()
                .Which.Primary.Username.Should().Be("elma_gercek");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    // R5-02: Limit SATIRI kesiyor, kart ise GroupId'ye göre topluyor. Kesilen
    // üye geri getirilmezse sorun "eski kartın görünmemesi" değil — GÖRÜNEN
    // kartın kendi toplamı eksiliyor. Ödeme komutu bu toplamı tükettiği için
    // eksik toplam doğrudan yanlış tutarlı ödeme isteğine dönüşür.
    [Fact]
    public void Search_GrubunLimitDisindaKalanUyesiKartToplamindaSayilir()
    {
        var (db, customers, _, _, _, _, _, path, sut) = Setup();
        try
        {
            using var _db = db;
            var telefon = TestPhone.NewE164();
            // Aynı kişinin iki satırı: yeni instagram (100) + çok eski tiktok (200).
            customers.Insert(new Customer("g-new", "instagram", "elma_yeni", "Ali Veli", null,
                1000, 900_000, false, null, null, 1, 100m, null, null, null, GroupId: "grp-1"));
            customers.Insert(new Customer("g-old", "tiktok", "elma_eski", "Ali Veli", null,
                1000, 1, false, null, null, 2, 200m, null, null, telefon,
                GroupId: "grp-1"));

            // 60 dolgu: arada kalıp ilk 50'yi doldururlar, eski üye dışarıda kalır.
            for (var i = 0; i < 60; i++)
            {
                customers.Insert(new Customer($"f{i:D2}", "instagram", $"elma_dolgu{i:D2}", null, null,
                    1000, 100_000 + i, false, null, null, 0, 0m, null, null, null));
            }

            sut.Query = "elma";

            var card = sut.Results.Should().ContainSingle(c => c.IsGroup).Subject;
            card.Members.Should().HaveCount(2);
            card.TotalAmount.Should().Be(300m);
            // Birincil üye telefonlu olan: kart iletişimsiz görünmemeli.
            card.Primary.Id.Should().Be("g-old");
            card.Phone.Should().Be(telefon);
            card.Platforms.Should().BeEquivalentTo(new[] { "instagram", "tiktok" });
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task OpenWhatsApp_PhoneRequired_ShowsDialogThenRetries()
    {
        var (db, customers, sessions, labels, launcher, dialogs, _, path, sut) = Setup();
        try
        {
            using var _db = db;
            var alice = new Customer("c1", "twitch", "alice", "Alice", null,
                100, 100, false, null, null, 0, 0m, null, null, null);
            customers.Insert(alice);
            sessions.Insert(new StreamSession("s1", "Live", 100, null, Array.Empty<string>(), null));
            labels.Insert(new Label("l1", "s1", "c1", "twitch", "alice", "Apple", null, 50m, 110, 120));
            sessions.End("s1", 200);

            dialogs.PhoneEntryResult = id => { customers.UpdatePhone(id, TestPhone.NewE164()); return true; };

            sut.RefreshSearch();
            await sut.OpenWhatsAppCommand.ExecuteAsync(sut.Results[0]);

            dialogs.PhoneEntryShownFor.Should().ContainSingle().Which.Should().Be("c1");
            launcher.LaunchedUrls.Should().HaveCount(1);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task OpenWhatsApp_PhoneAlreadyValid_LaunchesDirectly()
    {
        var (db, customers, sessions, labels, launcher, dialogs, _, path, sut) = Setup();
        try
        {
            using var _db = db;
            var alice = new Customer("c1", "twitch", "alice", "Alice", null,
                100, 100, false, null, null, 0, 0m, null, null, TestPhone.NewE164());
            customers.Insert(alice);
            sessions.Insert(new StreamSession("s1", "Live", 100, null, Array.Empty<string>(), null));
            labels.Insert(new Label("l1", "s1", "c1", "twitch", "alice", "Apple", null, 50m, 110, 120));
            sessions.End("s1", 200);

            sut.RefreshSearch();
            await sut.OpenWhatsAppCommand.ExecuteAsync(sut.Results[0]);

            dialogs.PhoneEntryShownFor.Should().BeEmpty();
            launcher.LaunchedUrls.Should().HaveCount(1);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task OpenWhatsApp_SendPending_WarnsOperatorInsteadOfSilentSuccess()
    {
        // Bu testin yokluğu hatayı hayatta tuttu: servis in_progress'i "Sent"
        // sayıyordu ve VM Sent için HİÇBİR dal çalıştırmıyor — ne wa.me, ne
        // mesaj, ne uyarı. Operatör için sonuç sessiz bir no-op'tu ve mesajın
        // gittiğini varsayıyordu. Sonuç bilinmiyorsa bunu SÖYLEMEK zorundayız.
        var (db, customers, sessions, labels, launcher, dialogs, _, path, sut) =
            Setup(cloudApiInProgress: true);
        try
        {
            using var _db = db;
            customers.Insert(new Customer("c1", "twitch", "alice", "Alice", null,
                100, 100, false, null, null, 0, 0m, null, null, TestPhone.NewE164()));
            sessions.Insert(new StreamSession("s1", "Live", 100, null, Array.Empty<string>(), null));
            labels.Insert(new Label("l1", "s1", "c1", "twitch", "alice", "Apple", null, 50m, 110, 120));
            sessions.End("s1", 200);

            sut.RefreshSearch();
            await sut.OpenWhatsAppCommand.ExecuteAsync(sut.Results[0]);

            // Gönderim gerçekten uçuşta olabilir → wa.me açılmaz (çift mesaj riski).
            launcher.LaunchedUrls.Should().BeEmpty();
            // Ama operatör bilgilendirilir — hata kutusu değil, doğrulama uyarısı.
            dialogs.InfosShown.Should().ContainSingle()
                .Which.Should().Contain("doğrulayın");
            dialogs.ErrorsShown.Should().BeEmpty();
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    // R4-07: Telefon diyaloğundan SONRAKİ çağrının sonucu okunmuyordu. Operatör
    // numarayı düzeltiyor, ikinci gönderim belirsiz dönüyor ve ekranda hiçbir
    // şey olmuyordu — "mesaj gitti" sanıp bekliyordu. Bildirim iki yolda da
    // aynı yerden geçmeli ve TAM BİR KEZ görünmeli.
    [Fact]
    public async Task OpenWhatsApp_TelefonKaydedildiktenSonrakiBelirsizSonucDaBildirilir()
    {
        var (db, customers, sessions, labels, launcher, dialogs, _, path, sut) =
            Setup(cloudApiInProgress: true);
        try
        {
            using var _db = db;
            // Telefonsuz müşteri → ilk çağrı PhoneRequired (kontrol en başta).
            customers.Insert(new Customer("c1", "twitch", "alice", "Alice", null,
                100, 100, false, null, null, 0, 0m, null, null, null));
            sessions.Insert(new StreamSession("s1", "Live", 100, null, Array.Empty<string>(), null));
            labels.Insert(new Label("l1", "s1", "c1", "twitch", "alice", "Apple", null, 50m, 110, 120));
            sessions.End("s1", 200);

            dialogs.PhoneEntryResult = id => { customers.UpdatePhone(id, TestPhone.NewE164()); return true; };

            sut.RefreshSearch();
            await sut.OpenWhatsAppCommand.ExecuteAsync(sut.Results[0]);

            dialogs.PhoneEntryShownFor.Should().ContainSingle().Which.Should().Be("c1");
            // İkinci çağrı SendPending döndü: sessiz kalınamaz.
            dialogs.InfosShown.Should().ContainSingle()
                .Which.Should().Contain("doğrulayın");
            launcher.LaunchedUrls.Should().BeEmpty();
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    // R4-08: Tutar listeyle birlikte S1'den okunuyor, kapsam ise tıklama anında
    // yeniden okunuyordu. Araya S2 biterse S1'in TUTARI S2 kapsamına yazılıyordu.
    // Kapsam artık sadece etiket değil, finansal işlemin KİMLİĞİ (PaymentJob
    // anahtarı) — tutar ile kimlik aynı anlık görüntüden gelmek zorunda.
    [Fact]
    public async Task OpenWhatsApp_ListeKurulduktanSonraYeniYayinBitse_IslemListedekiYayinaGider()
    {
        var (db, customers, sessions, labels, _, _, jobs, path, sut) =
            Setup(cloudApiInProgress: true);
        try
        {
            using var _db = db;
            // Bakiye/iş akışı yalnız GUID biçimli müşteri kimliğinde çalışır.
            var cid = Guid.NewGuid().ToString("N");
            customers.Insert(new Customer(cid, "twitch", "alice", "Alice", null,
                100, 100, false, null, null, 0, 0m, null, null, TestPhone.NewE164()));
            sessions.Insert(new StreamSession("s1", "Yayın 1", 100, null, Array.Empty<string>(), null));
            labels.Insert(new Label("l1", "s1", cid, "twitch", "alice", "Apple", null, 50m, 110, 120));
            sessions.End("s1", 200);

            // Liste, S1 son biten yayınken kurulur (yayın-içi tutarlar S1'den).
            sut.LastStreamShoppersOnly = true;
            sut.Results.Should().ContainSingle();

            // Operatör tıklamadan önce S2 biter. Ekran YENİLENMEZ — gördüğü
            // rakam hâlâ S1'in.
            sessions.Insert(new StreamSession("s2", "Yayın 2", 300, null, Array.Empty<string>(), null));
            sessions.End("s2", 400);

            await sut.OpenWhatsAppCommand.ExecuteAsync(sut.Results[0]);

            // İşin kimliği ekranda görünen yayına bağlı olmalı.
            var job = jobs.Snapshot.Should().ContainSingle().Subject;
            job.ScopeKey.Should().Be("session:s1");
            job.ProductTotal.Should().Be(50m);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    // ── C9 (U12): liste açıkken senkron kopyayı asıl kayda taşıdı ───────────
    //
    // Liste anlık görüntüsü tutarı Id başına tuttu (_streamAmounts[m.Id], card.TotalAmount):
    // taşımadan sonra kopyanın kartı yalnız kendi yazımının payını bilir, ödeme işi ise asıl
    // kaydın Id'sinde açılır — iki bayat karta tıklamak aynı kişi için iki iş açardı. Kartın
    // Id'si artık güncel değilse istek GÖNDERİLMEZ: liste yenilenir, operatör yeniden seçer.
    // Taşıma yoksa davranış değişmez (tutar, kiralanan güncel Id için okunur = kartınki).

    private const long SyncNow = 1_791_000_000;

    /// <summary>Senkronlu kurulum: ödeme servisi Id'yi çözer ve müşteriyi kiralar; dönen senkron
    /// deposu AYNI kümeyle taşır (DI'daki tekil örnek gibi).</summary>
    private static (CustomerSearchViewModel Sut, CustomerSyncRepository Sync) Synced(
        InMemorySqlite db, CustomerRepository customers, SessionRepository sessions, LabelRepository labels,
        InMemoryPaymentJobStore jobs, string settingsPath, FakeDialogService dialogs)
    {
        var busy = new CustomerBusySet();
        var (api, license) = PaymentRequestServiceTestHelpers.InProgressCloudApiClient();
        var store = new SettingsStore(settingsPath);
        var payment = new PaymentRequestService(store, new WhatsAppMessageBuilder(),
            new FakeUrlLauncher(), api, license, jobs, LocalShipping.Of(store), log: null, customers: customers, busy: busy);
        var customerService = new CustomerService(customers, sessions, labels, Mock.Of<IClock>(c => c.UnixNow() == 1L));
        return (new CustomerSearchViewModel(customers, customerService, sessions, labels, payment, dialogs),
                new CustomerSyncRepository(db, busy));
    }

    /// <summary>Aynı kişinin iki yazımı (harf farkı): taşımadan önce iki satır, iki kart.</summary>
    private static (string Copy, string Canonical) TwoSpellings(
        CustomerRepository customers, decimal copyTotal, decimal canonicalTotal)
    {
        var copy = Guid.NewGuid().ToString("N");
        var canonical = Guid.NewGuid().ToString("N");
        customers.Insert(new Customer(copy, "tiktok", "ornek.musteri", "Örnek Müşteri", null,
            100, 100, false, null, null, 1, copyTotal, null, null, TestPhone.NewE164()));
        customers.Insert(new Customer(canonical, "tiktok", "Ornek.Musteri", "Örnek Müşteri", null,
            100, 101, false, null, null, 1, canonicalTotal, null, null, TestPhone.NewE164()));
        return (copy, canonical);
    }

    [Fact]
    public async Task OpenWhatsApp_yayin_listesi_acikken_tasinan_kopyanin_karti_istek_gondermez_liste_yenilenir()
    {
        var (db, customers, sessions, labels, _, dialogs, jobs, path, _) = Setup(cloudApiInProgress: true);
        try
        {
            using var _db = db;
            var (sut, sync) = Synced(db, customers, sessions, labels, jobs, path, dialogs);
            var (copy, canonical) = TwoSpellings(customers, 0m, 0m);
            sessions.Insert(new StreamSession("s1", "Yayın 1", 100, null, Array.Empty<string>(), null));
            labels.Insert(new Label("l1", "s1", copy, "tiktok", "ornek.musteri", "Elma", null, 100m, 110, 120));
            labels.Insert(new Label("l2", "s1", canonical, "tiktok", "Ornek.Musteri", "Armut", null, 150m, 111, 121));
            sessions.End("s1", 200);

            sut.LastStreamShoppersOnly = true;
            sut.Results.Should().HaveCount(2, "taşımadan önce iki satır, iki kart");
            var copyCard = sut.Results.Single(c => c.Primary.Id == copy);

            // Liste açıkken push yanıtı kopyayı asıl kayda taşıdı; ekran yenilenmedi.
            sync.RekeyToLocal(copy, canonical, pushedThroughSeq: long.MaxValue, nowUnix: SyncNow)
                .Should().Be(RekeyResult.Rekeyed);

            await sut.OpenWhatsAppCommand.ExecuteAsync(copyCard);

            jobs.Snapshot.Should().BeEmpty("bayat kartın tutarı yalnız kopyanın 100'ü — istek gönderilmez");
            dialogs.InfosShown.Should().ContainSingle().Which.Should().Contain("tekrar seçin");
            var refreshed = sut.Results.Should().ContainSingle("liste yenilendi: kişi tek kart").Subject;
            refreshed.Primary.Id.Should().Be(canonical);

            // Operatör yenilenen kartı seçer: kişinin tam yayın toplamı.
            await sut.OpenWhatsAppCommand.ExecuteAsync(refreshed);

            var job = jobs.Snapshot.Should().ContainSingle().Subject;
            job.CustomerId.Should().Be(canonical);
            job.ScopeKey.Should().Be("session:s1");
            job.ProductTotal.Should().Be(250m);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task OpenWhatsApp_liste_acikken_tasinan_kopyanin_karti_kumulatif_istek_gondermez_liste_yenilenir()
    {
        var (db, customers, sessions, labels, _, dialogs, jobs, path, _) = Setup(cloudApiInProgress: true);
        try
        {
            using var _db = db;
            var (sut, sync) = Synced(db, customers, sessions, labels, jobs, path, dialogs);
            var (copy, canonical) = TwoSpellings(customers, copyTotal: 100m, canonicalTotal: 150m);
            // W1-03: taşıma toplamı etiketlerden türetir — sayaçların arkasında basılmış etiketler olmalı.
            sessions.Insert(new StreamSession("s1", "Yayın 1", 100, null, Array.Empty<string>(), null));
            labels.Insert(new Label("l1", "s1", copy, "tiktok", "ornek.musteri", "Elma", null, 100m, 110, 120));
            labels.Insert(new Label("l2", "s1", canonical, "tiktok", "Ornek.Musteri", "Armut", null, 150m, 111, 121));
            sessions.End("s1", 200);

            sut.RefreshSearch();
            sut.Results.Should().HaveCount(2, "taşımadan önce iki satır, iki kart");
            var copyCard = sut.Results.Single(c => c.Primary.Id == copy);

            sync.RekeyToLocal(copy, canonical, pushedThroughSeq: long.MaxValue, nowUnix: SyncNow)
                .Should().Be(RekeyResult.Rekeyed);

            await sut.OpenWhatsAppCommand.ExecuteAsync(copyCard);

            jobs.Snapshot.Should().BeEmpty("bayat kart — istek gönderilmez");
            dialogs.InfosShown.Should().ContainSingle().Which.Should().Contain("tekrar seçin");
            var refreshed = sut.Results.Should().ContainSingle("liste yenilendi: kişi tek kart").Subject;

            await sut.OpenWhatsAppCommand.ExecuteAsync(refreshed);

            var job = jobs.Snapshot.Should().ContainSingle().Subject;
            job.CustomerId.Should().Be(canonical);
            job.ScopeKey.Should().Be("cumulative");
            job.ProductTotal.Should().Be(250m, "taşınan etiketler dahil asıl kaydın cirosu (100 + 150)");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    /// <summary>Kopya (tek başına kart) + aynı kişinin grubu (asıl kayıt telefonsuz, Instagram satırı
    /// telefonlu — grup kartının birincili o). Yayında: kopya 100, asıl kayıt 150, Instagram 50.</summary>
    private static (string Copy, string Canonical, string Ig) GroupScenario(
        CustomerRepository customers, SessionRepository sessions, LabelRepository labels)
    {
        var copy = Guid.NewGuid().ToString("N");
        var canonical = Guid.NewGuid().ToString("N");
        var ig = Guid.NewGuid().ToString("N");
        customers.Insert(new Customer(copy, "tiktok", "ornek.musteri", "Örnek Müşteri", null,
            100, 100, false, null, null, 1, 100m, null, null, TestPhone.NewE164()));
        customers.Insert(new Customer(canonical, "tiktok", "Ornek.Musteri", "Örnek Müşteri", null,
            100, 101, false, null, null, 1, 150m, null, null, null, GroupId: "grp-1"));
        customers.Insert(new Customer(ig, "instagram", "ornek_ig", "Örnek Müşteri", null,
            100, 102, false, null, null, 1, 50m, null, null, TestPhone.NewE164(), GroupId: "grp-1"));
        sessions.Insert(new StreamSession("s1", "Yayın 1", 100, null, Array.Empty<string>(), null));
        labels.Insert(new Label("l1", "s1", copy, "tiktok", "ornek.musteri", "Elma", null, 100m, 110, 120));
        labels.Insert(new Label("l2", "s1", canonical, "tiktok", "Ornek.Musteri", "Armut", null, 150m, 111, 121));
        labels.Insert(new Label("l3", "s1", ig, "instagram", "ornek_ig", "Kiraz", null, 50m, 112, 122));
        sessions.End("s1", 200);
        return (copy, canonical, ig);
    }

    // İnceleme PROBE_D: taşımadan sonra iki bayat kart (kopyanınki ve grubunki) aynı kişi için iki iş
    // açıyordu (asıl kayıtta 300 + Instagram satırında 300). Kopyanın kartı reddedilir; grup kartının
    // Id'si güncel, tutarı kiralanan Id'nin grubu üzerinden okunur — kişi için TEK istek.
    [Fact]
    public async Task OpenWhatsApp_tasimadan_sonra_iki_bayat_kart_ikinci_istek_acmaz()
    {
        var (db, customers, sessions, labels, _, dialogs, jobs, path, _) = Setup(cloudApiInProgress: true);
        try
        {
            using var _db = db;
            var (sut, sync) = Synced(db, customers, sessions, labels, jobs, path, dialogs);
            var (copy, canonical, ig) = GroupScenario(customers, sessions, labels);
            sut.LastStreamShoppersOnly = true;
            sut.Results.Should().HaveCount(2);
            var copyCard = sut.Results.Single(c => c.Primary.Id == copy);
            var groupCard = sut.Results.Single(c => c.GroupId == "grp-1");
            groupCard.Primary.Id.Should().Be(ig, "ön koşul: grubun telefonlu satırı birincil");

            sync.RekeyToLocal(copy, canonical, pushedThroughSeq: long.MaxValue, nowUnix: SyncNow)
                .Should().Be(RekeyResult.Rekeyed);
            await sut.OpenWhatsAppCommand.ExecuteAsync(copyCard);
            await sut.OpenWhatsAppCommand.ExecuteAsync(groupCard);

            dialogs.InfosShown.Should().ContainSingle().Which.Should().Contain("tekrar seçin");
            var job = jobs.Snapshot.Should().ContainSingle("kişi için tek istek").Subject;
            // Sahip kartın birincili değil, belirlenimli kural: taşıma kopyanın telefonunu asıl kayda
            // getirdi, iki telefonlu üyeden küçük Id'li olan sahiptir (iki bilgisayar aynısını seçer).
            job.CustomerId.Should().Be(customers.GetPaymentPerson(ig).OwnerId);
            job.ProductTotal.Should().Be(300m, "kişinin bu yayındaki satışı 100 + 150 + 50");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    // İnceleme PROBE_E: taşıma yokken davranış değişmez — yeniden okunan tutar kartınkiyle aynı.
    [Fact]
    public async Task OpenWhatsApp_tasima_yokken_tutar_kartinkiyle_ayni()
    {
        var (db, customers, sessions, labels, _, dialogs, jobs, path, _) = Setup(cloudApiInProgress: true);
        try
        {
            using var _db = db;
            var (sut, _) = Synced(db, customers, sessions, labels, jobs, path, dialogs);
            GroupScenario(customers, sessions, labels);

            sut.LastStreamShoppersOnly = true;
            await sut.OpenWhatsAppCommand.ExecuteAsync(sut.Results.Single(c => c.GroupId == "grp-1"));
            jobs.Snapshot.Single(j => j.ScopeKey == "session:s1").ProductTotal.Should().Be(200m, "yayın: 150 + 50");

            sut.LastStreamShoppersOnly = false;
            var groupCard = sut.Results.Single(c => c.GroupId == "grp-1");
            await sut.OpenWhatsAppCommand.ExecuteAsync(groupCard);
            jobs.Snapshot.Single(j => j.ScopeKey == "cumulative").ProductTotal.Should().Be(groupCard.TotalAmount);
            dialogs.InfosShown.Should().NotContain(m => m.Contains("tekrar seçin"));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    // W3 (spec 2026-10-13 §6.1 "para yolları sayacı okumaz"): Customer.TotalAmount bir önbellek; kümülatif istek
    // Σ üyelerin sayacını değil, kişinin bütün üyelerinin etiketlerini (LabelRules.Contribution) ister. Sayaç
    // bozulsa da (kaçan bir türetme, eski bir fark sayacı) istenen tutar etiketlerden doğru çıkar.
    [Fact]
    public async Task OpenWhatsApp_bozuk_sayacli_kartta_istenen_tutar_etiketlerden()
    {
        var (db, customers, sessions, labels, _, dialogs, jobs, path, _) = Setup(cloudApiInProgress: true);
        try
        {
            using var _db = db;
            var (sut, _) = Synced(db, customers, sessions, labels, jobs, path, dialogs);
            var tt = Guid.NewGuid().ToString("N");
            var ig = Guid.NewGuid().ToString("N");
            customers.Insert(new Customer(tt, "tiktok", "ornek.musteri", "Örnek Müşteri", null,
                100, 101, false, null, null, 0, 0m, null, null, TestPhone.NewE164(), GroupId: "grp-1"));
            customers.Insert(new Customer(ig, "instagram", "ornek_ig", "Örnek Müşteri", null,
                100, 102, false, null, null, 0, 0m, null, null, null, GroupId: "grp-1"));
            sessions.Insert(new StreamSession("s1", "Yayın 1", 100, null, Array.Empty<string>(), null));
            labels.Insert(new Label("l1", "s1", tt, "tiktok", "ornek.musteri", "Elma", null, 100m, 110, 120));
            labels.Insert(new Label("l4", "s1", tt, "tiktok", "ornek.musteri", "Kuyrukta", null, 30m, 111, null));
            labels.Insert(new Label("l5", "s1", ig, "instagram", "ornek_ig", "İptal", null, 20m, 112, 122));
            sessions.End("s1", 200);
            sessions.Insert(new StreamSession("s2", "Yayın 2", 300, null, Array.Empty<string>(), null));
            labels.Insert(new Label("l2", "s2", ig, "instagram", "ornek_ig", "Armut", null, 50m, 310, 320));
            labels.Insert(new Label("l3", "s2", tt, "tiktok", "ornek.musteri", "Kargo", null, 25m, 311, 321,
                IsShippingFee: true));
            labels.Insert(new Label("l6", "s2", tt, "tiktok", "ornek.musteri", "Yedek", null, 13m, 312, 322,
                IsTentativeBackup: true));
            sessions.End("s2", 400);
            labels.MarkCancelled(new[] { "l5" }, cancelledAt: 130, reason: "iptal");
            // Sayaç bozuk: etiketlerle tutmuyor.
            using (var c = db.Open())
                Dapper.SqlMapper.Execute(c, "UPDATE Customer SET TotalAmount = 999 WHERE GroupId = 'grp-1'");

            sut.RefreshSearch();
            var card = sut.Results.Should().ContainSingle(c => c.GroupId == "grp-1").Subject;
            card.TotalAmount.Should().Be(1998m, "ön koşul: kart sayacı gösteriyor");
            await sut.OpenWhatsAppCommand.ExecuteAsync(card);

            var job = jobs.Snapshot.Should().ContainSingle().Subject;
            job.ScopeKey.Should().Be("cumulative");
            job.ProductTotal.Should().Be(175m,
                "iki üye, iki yayın: 100 + 50 + kargo ücreti satırı 25; basılmamış, iptal ve yedek hariç");

            // Yayın kapsamı aynı tanımın oturum süzgeçli hâli (son yayın s2: 50 + 25).
            sut.LastStreamShoppersOnly = true;
            await sut.OpenWhatsAppCommand.ExecuteAsync(sut.Results.Single(c => c.GroupId == "grp-1"));
            jobs.Snapshot.Single(j => j.ScopeKey == "session:s2").ProductTotal.Should().Be(75m);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    // ── Birleştirme onayı (spec 2026-12-21 §9.1) ────────────────────────

    private static Customer MergeAccount(string? phone = null)
        => new(Guid.NewGuid().ToString("N"), "instagram", "u" + Guid.NewGuid().ToString("N")[..10], null, null,
            100, 100, false, null, null, 0, 0m, null, null, phone);

    private static CustomerSearchViewModel.CustomerCard CardOf(Customer c)
        => new() { Primary = c, Members = new[] { c } };

    [Fact]
    public async Task Vazgecilirse_MergeIntoGroup_cagrilmaz()
    {
        var (db, customers, _, _, _, dialogs, _, path, sut) = Setup();
        try
        {
            using var _db = db;
            var a = MergeAccount(TestPhone.NewE164());
            var b = MergeAccount();
            customers.Insert(a);
            customers.Insert(b);
            sut.SelectedCards.Add(CardOf(a));
            sut.SelectedCards.Add(CardOf(b));
            dialogs.MergeConfirmResult = _ => false;

            await sut.MergeSelectedCommand.ExecuteAsync(null);

            dialogs.MergeConfirmations.Should().ContainSingle()
                .Which.Columns.Should().HaveCount(2, "seçilen kartların bütün satırları sütun sütun");
            customers.GetById(a.Id)!.GroupId.Should().BeNull();
            customers.GetById(b.Id)!.GroupId.Should().BeNull();
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task Onaylanirsa_secilen_kartlari_birlestirir()
    {
        var (db, customers, _, _, _, dialogs, _, path, sut) = Setup();
        try
        {
            using var _db = db;
            var a = MergeAccount(TestPhone.NewE164());
            var b = MergeAccount();
            customers.Insert(a);
            customers.Insert(b);
            sut.SelectedCards.Add(CardOf(a));
            sut.SelectedCards.Add(CardOf(b));
            dialogs.MergeConfirmResult = _ => true;

            await sut.MergeSelectedCommand.ExecuteAsync(null);

            var group = customers.GetById(a.Id)!.GroupId;
            group.Should().NotBeNullOrEmpty();
            customers.GetById(b.Id)!.GroupId.Should().Be(group);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task Onayda_silinmis_uye_adsiz_gosterilir()
    {
        var (db, customers, _, _, _, dialogs, _, path, sut) = Setup();
        try
        {
            using var _db = db;
            var a = MergeAccount(TestPhone.NewE164());
            var b = MergeAccount(TestPhone.NewE164());
            customers.Insert(a);
            customers.Insert(b);
            using (var c = db.Open())
                Dapper.SqlMapper.Execute(c, "UPDATE Customer SET PurgedAt = 1 WHERE Id = @id", new { id = b.Id });
            sut.SelectedCards.Add(CardOf(a));
            sut.SelectedCards.Add(CardOf(b));

            await sut.MergeSelectedCommand.ExecuteAsync(null);

            var vm = dialogs.MergeConfirmations.Should().ContainSingle().Subject;
            vm.Columns.Should().ContainSingle(col => col.IsPurged).Which.Account.Should().Be("(silinmiş hesap)");
            vm.PhoneWarning.Should().BeNull("silinmiş üyenin telefonu karşılaştırmaya girmez");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
