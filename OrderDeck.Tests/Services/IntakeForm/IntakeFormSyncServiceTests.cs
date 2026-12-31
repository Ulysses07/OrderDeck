using Dapper;
using FluentAssertions;
using OrderDeck.App.Services.IntakeForm;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing.Api;
using OrderDeck.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace OrderDeck.Tests.Services.IntakeForm;

public sealed class IntakeFormSyncServiceTests
{
    private sealed class FakeClock : IClock
    {
        public long UnixNow() => 1714521600L;
        public DateTimeOffset Now => DateTimeOffset.FromUnixTimeSeconds(1714521600L);
    }

    private sealed class StubLicenseProvider : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey { get; set; }
    }

    private sealed class RecordingLogger : ILogger<IntakeFormSyncService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    // R9-D02/D03: imleç ve backfill işareti Customer satırlarıyla aynı SQLite
    // dosyasındaki SyncCursor tablosunda, lisans anahtarına bağlı.
    private const string TestLicenseKey = "LDK-TEST-FIXTURE";
    private const string CursorName = "intake-form-in";
    private const string BackfillMarkerName = "intake-fullname-backfill";
    private const string ReplayMarkerName = "intake-form-replay";

    private static (IntakeFormSyncService svc, CustomerRepository repo, SyncCursorRepository cursors, FakeHttpMessageHandler handler) Build(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        bool seedLicense = true,
        ILogger<IntakeFormSyncService>? log = null)
    {
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new CustomerRepository(db);
        var cursors = new SyncCursorRepository(db);

        var handler = new FakeHttpMessageHandler(responder);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://test.local") };
        var api = new LicenseApiClient(http, new OrderDeck.Licensing.Api.LicenseTokenStore());

        var licenseProvider = new StubLicenseProvider
        {
            CurrentLicenseKey = seedLicense ? TestLicenseKey : null
        };
        // Bu dosyanın testleri damgalı kipi sınar; taze bilgisayarın doldurma kipi (U14)
        // IntakeFormReplayTests'te. Oynatma bitmiş sayılır.
        cursors.Upsert(ReplayMarkerName, TestLicenseKey, seq: 2);

        var svc = new IntakeFormSyncService(api, repo, cursors, licenseProvider, new FakeClock(),
            log ?? NullLogger<IntakeFormSyncService>.Instance);
        return (svc, repo, cursors, handler);
    }

    [Fact]
    public async Task SyncOnceAsync_returns_zero_when_server_returns_empty()
    {
        var (svc, repo, _, _) = Build(_ => FakeHttpMessageHandler.Json(200, "[]"));

        var count = await svc.SyncOnceAsync();

        count.Should().Be(0);
    }

    [Fact]
    public async Task SyncOnceAsync_creates_customer_with_form_platform()
    {
        var (svc, repo, _, _) = Build(_ => FakeHttpMessageHandler.Json(200,
            """[{"id":"00000000-0000-0000-0000-000000000001","username":"ornekmusteri","fullName":"Örnek Müşteri","address":"Atatürk Cad","submittedAt":"2026-04-30T12:00:00Z"}]"""));

        var count = await svc.SyncOnceAsync();

        count.Should().Be(1);
        var customers = repo.Search("ornekmusteri", limit: 5);
        customers.Should().Contain(c => c.Platform == "form" && c.Username == "ornekmusteri");
    }

    [Fact]
    public async Task SyncOnceAsync_updates_existing_form_customer_on_second_pull()
    {
        var (svc, repo, _, _) = Build(_ => FakeHttpMessageHandler.Json(200,
            "[{\"id\":\"00000000-0000-0000-0000-000000000001\",\"username\":\"u1\",\"fullName\":\"Eski Ad\",\"address\":\"Eski\",\"submittedAt\":\"2026-04-30T11:00:00Z\"},{\"id\":\"00000000-0000-0000-0000-000000000002\",\"username\":\"u1\",\"fullName\":\"Yeni Ad\",\"address\":\"Yeni\",\"submittedAt\":\"2026-04-30T12:00:00Z\"}]"));

        await svc.SyncOnceAsync();

        var customer = repo.Search("u1", limit: 5).Single(c => c.Platform == "form");
        customer.DisplayName.Should().Be("Yeni Ad");
        customer.Address.Should().Be("Yeni");
    }

    [Fact]
    public async Task SyncOnceAsync_advances_cursor_to_max_submittedAt()
    {
        var (svc, _, cursors, handler) = Build(_ => FakeHttpMessageHandler.Json(200,
            """[{"id":"00000000-0000-0000-0000-000000000001","username":"u","fullName":"n","address":"a","submittedAt":"2026-04-30T12:00:00Z"}]"""));

        await svc.SyncOnceAsync();

        cursors.Get(CursorName, TestLicenseKey)!.UpdatedAt
            .Should().Be(new DateTimeOffset(2026, 4, 30, 12, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task SyncOnceAsync_cursor_carries_the_last_row_id_not_just_the_timestamp()
    {
        // Aynı damgayı paylaşan iki kayıt. İmleç yalnız damga olsaydı, sunucu
        // bir sonraki turda `> damga` sorulduğu için ikisini de bir daha hiç
        // döndürmezdi — ve atlanan satır bir müşteri KAYDI.
        var (svc, _, cursors, _) = Build(_ => FakeHttpMessageHandler.Json(200,
            """
            [{"id":"00000000-0000-0000-0000-0000000000bb","username":"b","fullName":"B","address":"a","submittedAt":"2026-04-30T12:00:00Z"},
             {"id":"00000000-0000-0000-0000-0000000000aa","username":"a","fullName":"A","address":"a","submittedAt":"2026-04-30T12:00:00Z"}]
            """));

        await svc.SyncOnceAsync();

        var row = cursors.Get(CursorName, TestLicenseKey)!;
        row.UpdatedAt.Should().Be(new DateTimeOffset(2026, 4, 30, 12, 0, 0, TimeSpan.Zero));
        // R3-01: imleç sunucunun teslim ettiği SON satırın Id'si — istemci
        // yeniden sıralamaz (sunucu SQL uniqueidentifier sırasıyla sayfalıyor).
        row.LastId.Should()
            .Be(Guid.Parse("00000000-0000-0000-0000-0000000000aa"));
    }

    [Fact]
    public async Task SyncOnceAsync_imlec_sunucunun_teslim_ettigi_son_satirdan_okunur()
    {
        // R3-01: node baytları SQL sırasını belirler: ...0001 < ...0002 (SQL),
        // ama .NET sırasında 00000000-... < ffffffff-... İstemci yeniden
        // sıralarsa imleç sunucu sayfa sınırının gerisinde kalır.
        var sqlSmall = Guid.Parse("ffffffff-ffff-ffff-ffff-000000000001"); // SQL: küçük, .NET: büyük
        var sqlBig   = Guid.Parse("00000000-0000-0000-0000-000000000002"); // SQL: büyük, .NET: küçük

        // Sunucunun teslim sırası (SQL uniqueidentifier): sqlSmall, sqlBig.
        var (svc, _, cursors, _) = Build(_ => FakeHttpMessageHandler.Json(200,
            $$"""
            [{"id":"{{sqlSmall}}","username":"u1","fullName":"Bir","address":"a","submittedAt":"2026-04-30T12:00:00Z"},
             {"id":"{{sqlBig}}","username":"u2","fullName":"İki","address":"a","submittedAt":"2026-04-30T12:00:00Z"}]
            """));

        await svc.SyncOnceAsync();

        cursors.Get(CursorName, TestLicenseKey)!.LastId.Should().Be(sqlBig,
            "imleç sunucunun teslim ettiği SON satır olmalı — .NET Guid sırasıyla yeniden seçilirse " +
            "aynı satırlar tekrar iner");
    }

    [Fact]
    public async Task SyncOnceAsync_sends_both_halves_of_the_cursor()
    {
        var (svc, _, cursors, handler) = Build(_ => FakeHttpMessageHandler.Json(200, "[]"));
        cursors.Upsert(CursorName, TestLicenseKey,
            updatedAt: new DateTimeOffset(2026, 4, 30, 12, 0, 0, TimeSpan.Zero),
            lastId: Guid.Parse("00000000-0000-0000-0000-0000000000cc"));

        await svc.SyncOnceAsync();

        handler.Requests[0].RequestUri!.Query.Should()
            .Contain("since=")
            .And.Contain("sinceId=00000000-0000-0000-0000-0000000000cc");
    }

    /// <summary>R9-D02 geri yükleme sözleşmesi: SyncCursor satırı yoksa baştan
    /// çekim (since parametresi hiç gönderilmez). Eski settings.json imleci
    /// TOHUM OLMAZ — settings yedeğin dışında yaşadığı için ileri kalmış
    /// değeri güncel adres/telefonu sonsuza dek atlatıyordu.</summary>
    [Fact]
    public async Task SyncOnceAsync_imlec_satiri_yoksa_bastan_ceker()
    {
        var (svc, _, _, handler) = Build(_ => FakeHttpMessageHandler.Json(200, "[]"));

        await svc.SyncOnceAsync();

        handler.Requests[0].RequestUri!.Query.Should().NotContain("since=",
            "satır yokken baştan çekim — UpsertPersonFromIntake idempotent");
    }

    /// <summary>R9-D02: lisans anahtarı yokken imleç hangi lisans adına
    /// ilerleyecek bilinemez — hiç başlama (kardeş sync servisleriyle tutarlı).</summary>
    [Fact]
    public async Task SyncOnceAsync_skips_when_no_license_key()
    {
        var (svc, _, _, handler) = Build(_ => FakeHttpMessageHandler.Json(200, "[]"),
            seedLicense: false);

        var count = await svc.SyncOnceAsync();

        count.Should().Be(0);
        handler.Requests.Should().BeEmpty("no HTTP calls when no license key");
    }

    [Fact]
    public async Task SyncOnceAsync_returns_zero_on_network_failure_and_does_not_advance_cursor()
    {
        var initial = new DateTimeOffset(2026, 4, 30, 10, 0, 0, TimeSpan.Zero);
        var (svc, _, cursors, _) = Build(_ => throw new HttpRequestException("dns fail"));
        cursors.Upsert(CursorName, TestLicenseKey, updatedAt: initial, lastId: Guid.Empty);

        var count = await svc.SyncOnceAsync();

        count.Should().Be(0);
        cursors.Get(CursorName, TestLicenseKey)!.UpdatedAt.Should().Be(initial);
    }

    [Fact]
    public async Task SyncOnceAsync_propagates_phone_from_dto_to_customer()
    {
        var telefon = TestPhone.NewE164();
        var (svc, repo, _, _) = Build(_ => FakeHttpMessageHandler.Json(200,
            $$"""[{"id":"00000000-0000-0000-0000-000000000001","username":"alice","fullName":"Alice","address":"Addr","phone":"{{telefon}}","submittedAt":"2026-04-30T12:00:00Z"}]"""));

        var count = await svc.SyncOnceAsync();

        count.Should().Be(1);
        var customer = repo.Search("alice", limit: 5).Single(c => c.Platform == "form");
        customer.Phone.Should().Be(telefon);
    }

    [Fact]
    public async Task SyncOnceAsync_youtube_channelId_merges_into_existing_chat_customer()
    {
        // Chat'ten kaydedilmiş YouTube müşterisi: Username=channelId.
        var telefon = TestPhone.NewE164();
        var (svc, repo, _, _) = Build(_ => FakeHttpMessageHandler.Json(200,
            $$"""[{"id":"00000000-0000-0000-0000-000000000001","username":"UCabc123","fullName":"Sibel G","address":"Ankara","phone":"{{telefon}}","submittedAt":"2026-04-30T12:00:00Z","youTubeUsername":"sibelg","youTubeChannelId":"UCabc123"}]"""));
        repo.Insert(new OrderDeck.Core.Customers.Customer(
            "yt1", "youtube", "UCabc123", "@sibelg", null,
            100, 100, false, null, null, 2, 180m, null, null, null));

        var count = await svc.SyncOnceAsync();

        count.Should().Be(1);
        // channelId ile birebir eşleşti → AYRI satır açılmadı, geçmiş korundu.
        var yts = repo.GetRecent(1000).Where(c => c.Platform == "youtube").ToList();
        yts.Should().HaveCount(1);
        yts[0].Id.Should().Be("yt1");
        yts[0].Phone.Should().Be(telefon);
        yts[0].TotalAmount.Should().Be(180m);
    }

    [Fact]
    public async Task SyncOnceAsync_form_birimlerini_SubmittedAt_ile_damgalar()
    {
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new CustomerRepository(db);
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(200,
            """[{"id":"00000000-0000-0000-0000-000000000001","username":"ayse_y","fullName":"Ayşe Y","address":"Adres","submittedAt":"2026-04-30T12:00:00Z","instagramUsername":"ayse_y"}]"""));
        var api = new LicenseApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://test.local") },
            new OrderDeck.Licensing.Api.LicenseTokenStore());
        var lisans = new StubLicenseProvider { CurrentLicenseKey = $"lisans-{Guid.NewGuid():N}" };
        new SyncCursorRepository(db).Upsert(ReplayMarkerName, lisans.CurrentLicenseKey!, seq: 2);
        var svc = new IntakeFormSyncService(api, repo, new SyncCursorRepository(db), lisans, new FakeClock(),
            NullLogger<IntakeFormSyncService>.Instance);

        await svc.SyncOnceAsync();

        var id = repo.FindByPlatformAndUsername("instagram", "ayse_y")!.Id;
        using var c = db.Open();
        c.ExecuteScalar<long?>("SELECT FullNameChangedAt FROM Customer WHERE Id = @id", new { id })
            .Should().Be(DateTimeOffset.Parse("2026-04-30T12:00:00Z").ToUnixTimeMilliseconds(),
                "damga işleme anı (FakeClock) değil, formun gönderim anı");
    }

    [Fact]
    public async Task SyncOnceAsync_eski_form_satirini_SubmittedAt_ile_damgalar()
    {
        // Platform alanı olmayan eski gönderim → UpsertFromIntakeForm yolu; o da formun
        // gönderim anını almalı (üç çağrının ikincisi).
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new CustomerRepository(db);
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(200,
            """[{"id":"00000000-0000-0000-0000-000000000001","username":"ayse_form","fullName":"Ayşe Y","address":"Adres","submittedAt":"2026-04-30T12:00:00Z"}]"""));
        var api = new LicenseApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://test.local") },
            new OrderDeck.Licensing.Api.LicenseTokenStore());
        var lisans = new StubLicenseProvider { CurrentLicenseKey = $"lisans-{Guid.NewGuid():N}" };
        new SyncCursorRepository(db).Upsert(ReplayMarkerName, lisans.CurrentLicenseKey!, seq: 2);
        var svc = new IntakeFormSyncService(api, repo, new SyncCursorRepository(db), lisans, new FakeClock(),
            NullLogger<IntakeFormSyncService>.Instance);

        await svc.SyncOnceAsync();

        var id = repo.FindByPlatformAndUsername("form", "ayse_form")!.Id;
        using var c = db.Open();
        c.ExecuteScalar<long?>("SELECT DisplayNameChangedAt FROM Customer WHERE Id = @id", new { id })
            .Should().Be(DateTimeOffset.Parse("2026-04-30T12:00:00Z").ToUnixTimeMilliseconds(),
                "damga işleme anı (FakeClock) değil, formun gönderim anı");
    }

    [Fact]
    public async Task BackfillFullNamesOnceAsync_adi_SubmittedAt_ile_damgalar()
    {
        // Üç çağrının üçüncüsü: geriye dönük ad doldurma da formun gönderim anını alır.
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new CustomerRepository(db);
        repo.Insert(new OrderDeck.Core.Customers.Customer(
            "ig1", "instagram", "ayse_y", "ayse_y", null,
            100, 100, false, null, null, 0, 0m, null, null, null));
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(200,
            """[{"id":"00000000-0000-0000-0000-000000000001","username":"ayse_y","fullName":"Ayşe Y","address":"Adres","submittedAt":"2026-04-30T12:00:00Z","instagramUsername":"ayse_y"}]"""));
        var api = new LicenseApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://test.local") },
            new OrderDeck.Licensing.Api.LicenseTokenStore());
        var lisans = new StubLicenseProvider { CurrentLicenseKey = $"lisans-{Guid.NewGuid():N}" };
        new SyncCursorRepository(db).Upsert(ReplayMarkerName, lisans.CurrentLicenseKey!, seq: 2);
        var svc = new IntakeFormSyncService(api, repo, new SyncCursorRepository(db), lisans, new FakeClock(),
            NullLogger<IntakeFormSyncService>.Instance);

        (await svc.BackfillFullNamesOnceAsync()).Should().Be(1);

        using var c = db.Open();
        c.ExecuteScalar<long?>("SELECT FullNameChangedAt FROM Customer WHERE Id = 'ig1'")
            .Should().Be(DateTimeOffset.Parse("2026-04-30T12:00:00Z").ToUnixTimeMilliseconds(),
                "damga doldurma anı değil, formun gönderim anı");
    }

    [Fact]
    public async Task SyncOnceAsync_bos_form_kimligi_sonraki_formlari_kilitlemez_turetilmis_grup_her_bilgisayarda_ayni()
    {
        // JSON'da "id" yok → Guid.Empty. Depo boş kimliği reddeder (yeni grup ondan türer); servis
        // ona hiç boş kimlik geçmez, her bilgisayarda aynı çıkan türetilmiş kimliği kullanır. Tek
        // bozuk gönderim sayfanın geri kalanını ve imleci kilitlememeli.
        const string page =
            """
            [{"username":"ayse_y","fullName":"Ayşe Y","address":"Adres","submittedAt":"2026-04-30T11:00:00Z","instagramUsername":"ayse_y"},
             {"id":"00000000-0000-0000-0000-000000000002","username":"fatma_k","fullName":"Fatma K","address":"Adres 2","submittedAt":"2026-04-30T12:00:00Z","instagramUsername":"fatma_k"}]
            """;
        var lisans = $"lisans-{Guid.NewGuid():N}";
        async Task<(CustomerRepository Repo, SyncCursorRepository Cursors, int Count)> RunOnFreshDb()
        {
            var db = new InMemorySqlite();
            new MigrationRunner(db).Run();
            var repo = new CustomerRepository(db);
            var cursors = new SyncCursorRepository(db);
            cursors.Upsert(ReplayMarkerName, lisans, seq: 2);
            var api = new LicenseApiClient(
                new HttpClient(new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(200, page)))
                    { BaseAddress = new Uri("https://test.local") },
                new OrderDeck.Licensing.Api.LicenseTokenStore());
            var svc = new IntakeFormSyncService(api, repo, cursors,
                new StubLicenseProvider { CurrentLicenseKey = lisans }, new FakeClock(),
                NullLogger<IntakeFormSyncService>.Instance);
            return (repo, cursors, await svc.SyncOnceAsync());
        }

        var here = await RunOnFreshDb();
        var there = await RunOnFreshDb();

        here.Count.Should().Be(2);
        var emptyIdRow = here.Repo.FindByPlatformAndUsername("instagram", "ayse_y")!;
        emptyIdRow.FullName.Should().Be("Ayşe Y", "boş kimlikli form da uygulandı");
        here.Repo.FindByPlatformAndUsername("instagram", "fatma_k")!.FullName.Should().Be("Fatma K");
        var cursor = here.Cursors.Get(CursorName, lisans)!;
        cursor.LastId.Should().Be(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        cursor.UpdatedAt.Should().Be(new DateTimeOffset(2026, 4, 30, 12, 0, 0, TimeSpan.Zero));

        emptyIdRow.GroupId.Should().NotBeNullOrEmpty()
            .And.NotBe(Guid.Empty.ToString("N"))
            .And.Be(there.Repo.FindByPlatformAndUsername("instagram", "ayse_y")!.GroupId,
                "türetilmiş kimlik her bilgisayarda aynı — grup ayrışmaz");
    }

    [Theory]
    [InlineData("@")]
    [InlineData("@@")]
    [InlineData(" @ ")]
    public async Task SyncOnceAsync_kimligi_bos_kalan_form_atlanir_sonraki_formlari_kilitlemez(string bosTanitici)
    {
        // Kullanıcı tanıtıcı yerine yalnız "@" yazmış: ham alan dolu (servis kişi yoluna girer) ama
        // normalize edilince boş. Depo kimliksiz formu reddeder; imleç sayfanın SONUNDA ilerlediği
        // için bu tek form sonraki BÜTÜN formları her turda kilitliyordu. Form atlanır; uyarıya
        // yalnız gönderim Id'si yazılır (kişisel veri yok) ve sayfa günlüğünde sayılır.
        var bozukId = Guid.NewGuid();
        var sonrakiId = Guid.NewGuid();
        var tanitici = $"musteri_{Guid.NewGuid():N}";
        var bozukAd = $"Ad {Guid.NewGuid():N}";
        var bozukTelefon = TestPhone.NewE164();
        var log = new RecordingLogger();
        var (svc, repo, cursors, _) = Build(_ => FakeHttpMessageHandler.Json(200,
            $$"""
            [{"id":"{{bozukId}}","username":"{{bosTanitici}}","fullName":"{{bozukAd}}","address":"Adres","phone":"{{bozukTelefon}}","submittedAt":"2026-04-30T11:00:00Z","instagramUsername":"{{bosTanitici}}","tikTokUsername":"{{bosTanitici}}"},
             {"id":"{{sonrakiId}}","username":"{{tanitici}}","fullName":"Fatma K","address":"Adres 2","submittedAt":"2026-04-30T12:00:00Z","instagramUsername":"{{tanitici}}"}]
            """), log: log);

        var count = await svc.SyncOnceAsync();

        count.Should().Be(2, "imleç iki formun da ötesine geçti");
        repo.FindByPlatformAndUsername("instagram", tanitici)!.FullName.Should().Be("Fatma K",
            "kimliksiz formdan sonraki form uygulandı");
        repo.GetRecent(1000).Should().NotContain(c => c.Phone == bozukTelefon, "atlanan formdan satır açılmaz");
        var cursor = cursors.Get(CursorName, TestLicenseKey)!;
        cursor.LastId.Should().Be(sonrakiId);
        cursor.UpdatedAt.Should().Be(new DateTimeOffset(2026, 4, 30, 12, 0, 0, TimeSpan.Zero));

        var uyari = log.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle().Subject.Message;
        uyari.Should().Contain(bozukId.ToString());
        uyari.Should().NotContain(bozukAd).And.NotContain(bozukTelefon);
        log.Entries.Should().Contain(e => e.Level == LogLevel.Information && e.Message.Contains("1 skipped"),
            "atlanan form sayfa günlüğünde sayılır");
    }

    [Fact]
    public async Task SyncOnceAsync_bos_tanitici_yaninda_gecerli_kimlik_varsa_form_uygulanir()
    {
        // Atlama yalnız BÜTÜN tanıtıcılar boşa düşünce: "@" yanında geçerli bir kimlik varsa form
        // eskisi gibi uygulanır (depo boş tanıtıcıyı eler).
        var tanitici = $"musteri_{Guid.NewGuid():N}";
        var log = new RecordingLogger();
        var (svc, repo, _, _) = Build(_ => FakeHttpMessageHandler.Json(200,
            $$"""[{"id":"{{Guid.NewGuid()}}","username":"{{tanitici}}","fullName":"Fatma K","address":"Adres","submittedAt":"2026-04-30T12:00:00Z","instagramUsername":"@","tikTokUsername":"{{tanitici}}"}]"""),
            log: log);

        (await svc.SyncOnceAsync()).Should().Be(1);

        repo.FindByPlatformAndUsername("tiktok", tanitici)!.FullName.Should().Be("Fatma K");
        log.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Akistaki_fatura_alanlari_kisinin_satirlarina_blok_olarak_yazilir()
    {
        // Kurumsal form: blok kişinin formdaki iki kimlik satırına, formun damgasıyla. "Kargo adresiyle aynı" iken akışta
        // gelen fatura il, ilçe ve adresi yok sayılır. İkinci formda vergi no yok (Bireysel ya da sunucu çözemedi): öbür
        // fatura alanları dolu gelse de blok yok, masaüstü yalnız vergi nosuna bakar.
        const string title = "Örnek Tekstil Ltd. Şti.";
        var vkn = TestVkn.NewValid();
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var repo = new CustomerRepository(db);
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(200,
            $$"""
            [{"id":"{{Guid.NewGuid()}}","username":"ornek_hesap","fullName":"Örnek Müşteri","address":"Kargo Sk. 3","submittedAt":"2026-04-30T12:00:00Z","instagramUsername":"ornek_hesap","tikTokUsername":"ornekhesap","invoiceTitle":"{{title}}","invoiceTaxNumber":"{{vkn}}","invoiceTaxOffice":"Kadıköy","invoiceEInvoiceDeclared":true,"invoiceAddressSameAsShipping":true,"invoiceCity":"İzmir","invoiceDistrict":"Konak","invoiceAddress":"Atatürk Cd. 1"},
             {"id":"{{Guid.NewGuid()}}","username":"ornek.hesap","fullName":"Deneme Alıcı","address":"Kargo Sk. 5","submittedAt":"2026-04-30T12:05:00Z","instagramUsername":"ornek.hesap","invoiceTitle":"{{title}}","invoiceTaxNumber":null,"invoiceTaxOffice":"Kadıköy","invoiceEInvoiceDeclared":true,"invoiceAddressSameAsShipping":false,"invoiceCity":"İzmir","invoiceDistrict":"Konak","invoiceAddress":"Atatürk Cd. 1"}]
            """));
        var api = new LicenseApiClient(new HttpClient(handler) { BaseAddress = new Uri("https://test.local") },
            new OrderDeck.Licensing.Api.LicenseTokenStore());
        var lisans = new StubLicenseProvider { CurrentLicenseKey = $"lisans-{Guid.NewGuid():N}" };
        new SyncCursorRepository(db).Upsert(ReplayMarkerName, lisans.CurrentLicenseKey!, seq: 2);
        var svc = new IntakeFormSyncService(api, repo, new SyncCursorRepository(db), lisans, new FakeClock(),
            NullLogger<IntakeFormSyncService>.Instance);

        (await svc.SyncOnceAsync()).Should().Be(2);

        var expected = new InvoiceBlock(title, vkn, "Kadıköy", EInvoiceDeclared: true, AddressSameAsShipping: true,
            City: null, District: null, Address: null);
        foreach (var (platform, handle) in new[] { ("instagram", "ornek_hesap"), ("tiktok", "ornekhesap") })
        {
            var c = repo.FindByPlatformAndUsername(platform, handle)!;
            c.Invoice.Should().Be(expected, $"{platform}: 'aynı' iken akıştaki fatura il, ilçe ve adresi yazılmaz");
            c.InvoiceChangedAt.Should().Be(DateTimeOffset.Parse("2026-04-30T12:00:00Z").ToUnixTimeMilliseconds(),
                "damga formun gönderim anı");
        }
        var noTaxNumber = repo.FindByPlatformAndUsername("instagram", "ornek.hesap")!;
        noTaxNumber.FullName.Should().Be("Deneme Alıcı", "ön koşul: form uygulandı");
        using var conn = db.Open();
        conn.ExecuteScalar<int>(
                @"SELECT COUNT(*) FROM Customer WHERE Id = @id
                     AND COALESCE(InvoiceTitle, InvoiceTaxNumber, InvoiceTaxOffice, InvoiceEInvoiceDeclared,
                                  InvoiceAddressSameAsShipping, InvoiceCity, InvoiceDistrict, InvoiceAddress,
                                  InvoiceChangedAt) IS NULL",
                new { id = noTaxNumber.Id })
            .Should().Be(1, "vergi nosu yoksa blok yok: öbür fatura alanlarının hiçbiri yazılmaz");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Akistaki_fatura_adresi_yalniz_ayni_isaretsizken_bloga_gecer(bool? sameAsShipping)
    {
        // InvoiceOf'un adres dalı (Görev 9'un yetişmesi de onu kullanır): "Fatura adresi kargo adresiyle aynı" işaretsiz
        // (false) gelince akıştaki fatura il, ilçe ve adresi bloğa geçer, kargo adresinin parçaları değil. Alan hiç
        // gelmezse "aynı" sayılır (formun varsayılanı): fatura adres parçaları dolu gelse de yazılmaz. Kargo ve fatura
        // il/ilçe/adresi birbirinden, il ve ilçe de birbirinden farklı: bloğa kargo parçası ya da yer değiştirmiş parça
        // geçerse görülür. Beyan "aynı"nın gelen değerinden (false ya da yok) farklı, true: beyan argümanına "aynı"
        // bayrağı karışırsa iki dalda da görülür.
        const string title = "Örnek Tekstil Ltd. Şti.";
        var vkn = TestVkn.NewValid();
        var flag = sameAsShipping is { } same ? $",\"invoiceAddressSameAsShipping\":{(same ? "true" : "false")}" : "";
        var (svc, repo, _, _) = Build(_ => FakeHttpMessageHandler.Json(200,
            $$"""
            [{"id":"{{Guid.NewGuid()}}","username":"ornek_hesap","fullName":"Örnek Müşteri","address":"Kargo Sk. 3","city":"Ankara","district":"Çankaya","submittedAt":"2026-04-30T12:00:00Z","instagramUsername":"ornek_hesap","invoiceTitle":"{{title}}","invoiceTaxNumber":"{{vkn}}","invoiceTaxOffice":"Kadıköy","invoiceEInvoiceDeclared":true{{flag}},"invoiceCity":"İzmir","invoiceDistrict":"Konak","invoiceAddress":"Atatürk Cd. 1"}]
            """));

        (await svc.SyncOnceAsync()).Should().Be(1);

        var c = repo.FindByPlatformAndUsername("instagram", "ornek_hesap")!;
        (c.Address, c.City, c.District).Should().Be(("Kargo Sk. 3", "Ankara", "Çankaya"),
            "ön koşul: kargo adresi akıştan kendi birimine indi");
        if (sameAsShipping == false)
            c.Invoice.Should().Be(new InvoiceBlock(title, vkn, "Kadıköy", EInvoiceDeclared: true,
                    AddressSameAsShipping: false, City: "İzmir", District: "Konak", Address: "Atatürk Cd. 1"),
                "'aynı' işaretsiz: bloğa formun fatura il, ilçe ve adresi yazılır, beyan formunki");
        else
            c.Invoice.Should().Be(new InvoiceBlock(title, vkn, "Kadıköy", EInvoiceDeclared: true,
                    AddressSameAsShipping: true, City: null, District: null, Address: null),
                "bayrak gelmedi: 'aynı' sayılır, fatura adres parçaları yazılmaz, beyan formunki");
    }

    // ── FullName backfill (tek seferlik geriye-dönük düzeltme) ────────────

    [Fact]
    public async Task BackfillFullNamesOnceAsync_fills_missing_fullname_from_server()
    {
        var (svc, repo, cursors, _) = Build(_ => FakeHttpMessageHandler.Json(200,
            """[{"id":"00000000-0000-0000-0000-000000000001","username":"ornek.musteri","fullName":"Örnek Müşteri","address":"Adr","submittedAt":"2026-04-30T12:00:00Z","instagramUsername":"ornek.musteri"}]"""));
        // Chat'ten gelmiş IG satırı: DisplayName = takma ad, FullName boş.
        repo.Insert(new OrderDeck.Core.Customers.Customer(
            "ig1", "instagram", "ornek.musteri", "ornek.musteri", null,
            100, 100, false, null, null, 0, 0m, null, null, null));

        var updated = await svc.BackfillFullNamesOnceAsync();

        updated.Should().Be(1);
        repo.GetById("ig1")!.FullName.Should().Be("Örnek Müşteri");
        repo.GetById("ig1")!.DisplayName.Should().Be("ornek.musteri"); // dokunulmadı
        // R9-D03: "bitti" işareti = SyncCursor satırı, Seq = sürüm 2.
        cursors.Get(BackfillMarkerName, TestLicenseKey)!.Seq.Should().Be(2);
    }

    [Fact]
    public async Task BackfillFullNamesOnceAsync_is_noop_when_already_done()
    {
        bool called = false;
        var (svc, _, cursors, _) = Build(_ => { called = true; return FakeHttpMessageHandler.Json(200, "[]"); });
        cursors.Upsert(BackfillMarkerName, TestLicenseKey, seq: 2);

        var updated = await svc.BackfillFullNamesOnceAsync();

        updated.Should().Be(0);
        called.Should().BeFalse(); // sunucuya gitmedi
    }

    /// <summary>R9-D03 kontrollü onarım: eski kurulumların "bitti"si settings
    /// bool'undaydı (sürüm 1 sayılır) ve o dönemin imleç hatası işi yarım
    /// bırakmıştı. DB'de satır yokken (veya Seq &lt; 2) backfill YENİDEN koşar.</summary>
    [Fact]
    public async Task BackfillFullNamesOnceAsync_eski_surum_isareti_yeniden_kosturur()
    {
        bool called = false;
        var (svc, _, cursors, _) = Build(_ => { called = true; return FakeHttpMessageHandler.Json(200, "[]"); });
        cursors.Upsert(BackfillMarkerName, TestLicenseKey, seq: 1); // bool dönemi

        await svc.BackfillFullNamesOnceAsync();

        called.Should().BeTrue("sürüm 1 işareti güvenilmez — yarım kalmış olabilir");
        cursors.Get(BackfillMarkerName, TestLicenseKey)!.Seq.Should().Be(2);
    }

    /// <summary>R9-D03 (a): backfill imleci sunucunun teslim ettiği SON
    /// satırdan okunur — .NET Guid sırasıyla yeniden SIRALANMAZ. Eski
    /// OrderBy(...).Last() imleci sunucu sayfa sınırının gerisinde bırakıyor,
    /// döngü aynı satırları çekip 500 sayfa tavanına çarpıyordu.</summary>
    [Fact]
    public async Task BackfillFullNamesOnceAsync_imlec_sunucunun_teslim_ettigi_son_satirdan_okunur()
    {
        var sqlSmall = Guid.Parse("ffffffff-ffff-ffff-ffff-000000000001"); // SQL: küçük, .NET: büyük
        var sqlBig   = Guid.Parse("00000000-0000-0000-0000-000000000002"); // SQL: büyük, .NET: küçük

        var requests = new List<string>();
        var (svc, _, _, _) = Build(req =>
        {
            requests.Add(req.RequestUri!.PathAndQuery);
            if (requests.Count > 1) return FakeHttpMessageHandler.Json(200, "[]");
            // Tam sayfa (100 kayıt) — teslim sırasının SON satırı sqlBig.
            var items = new List<string>();
            for (var i = 0; i < 98; i++)
                items.Add($$"""{"id":"11111111-1111-1111-1111-{{i:D12}}","username":"u{{i}}","fullName":"N","address":"a","submittedAt":"2026-04-30T12:00:00Z"}""");
            items.Add($$"""{"id":"{{sqlSmall}}","username":"x","fullName":"N","address":"a","submittedAt":"2026-04-30T12:00:00Z"}""");
            items.Add($$"""{"id":"{{sqlBig}}","username":"y","fullName":"N","address":"a","submittedAt":"2026-04-30T12:00:00Z"}""");
            return FakeHttpMessageHandler.Json(200, "[" + string.Join(",", items) + "]");
        });

        await svc.BackfillFullNamesOnceAsync();

        requests.Should().HaveCount(2);
        requests[1].Should().Contain($"sinceId={sqlBig}",
            "ikinci istek teslim sırasının SON satırından devam etmeli — " +
            ".NET sırasına göre seçilseydi sqlSmall giderdi ve aynı sayfa tekrar inerdi");
    }

    /// <summary>R9-D03 (b): tur sınırına çarpan (veya iptal edilen) backfill işi
    /// YARIMDIR — "bitti" işareti yazılmaz, sonraki tur kaldığı yerden sürer. Eski kod
    /// tavana çarpınca bile bool'u true yazıyordu (denetim: 1000 kayıttan 599'u
    /// işlenmiş, kalan 401 sonsuza dek eksik). C10 incelemesi: tur başına en çok beş
    /// sayfa — arka plan işi backfill'i her turda dener; büyük lisansta 500 sayfa
    /// IP başına dakikada 100 isteklik sınırı her turda tüketirdi (429).</summary>
    [Fact]
    public async Task BackfillFullNamesOnceAsync_tur_sinirina_carpinca_bitti_isareti_yazilmaz()
    {
        // Her istekte AYNI tam sayfa dönen sunucu — iş ancak tur sınırıyla durur.
        var items = new List<string>();
        for (var i = 0; i < 100; i++)
            items.Add($$"""{"id":"11111111-1111-1111-1111-{{i:D12}}","username":"u{{i}}","fullName":"N","address":"a","submittedAt":"2026-04-30T12:00:00Z"}""");
        var page = "[" + string.Join(",", items) + "]";
        var (svc, _, cursors, handler) = Build(_ => FakeHttpMessageHandler.Json(200, page));

        await svc.BackfillFullNamesOnceAsync();

        handler.Requests.Should().HaveCount(5, "tur başına sayfa sınırı");
        (cursors.Get(BackfillMarkerName, TestLicenseKey)?.Seq ?? 0).Should().BeLessThan(2,
            "sınır çıkışı = iş yarım; işaret yazılırsa kalan satırlar sonsuza dek eksik kalır");
    }

    /// <summary>Tam sayfa (100 kayıt) — her çağrıda yeni Id'ler; sayfanın son Id'si kaydedilir.</summary>
    private static Func<HttpRequestMessage, HttpResponseMessage> FullPages(List<Guid> lastIds)
        => _ =>
        {
            var ids = Enumerable.Range(0, 100).Select(_ => Guid.NewGuid()).ToList();
            lastIds.Add(ids[^1]);
            return FakeHttpMessageHandler.Json(200, "[" + string.Join(",", ids.Select(id =>
                $$"""{"id":"{{id}}","username":"u","fullName":"N","address":"a","submittedAt":"2026-04-30T12:00:00Z"}""")) + "]");
        };

    [Fact]
    public async Task BackfillFullNamesOnceAsync_kaldigi_yerden_surer()
    {
        // Konum her sayfadan sonra işaret satırına yazılır (Seq < 2 iken): sonraki tur baştan değil,
        // kaldığı yerden çeker.
        var lastIds = new List<Guid>();
        var (svc, _, cursors, handler) = Build(FullPages(lastIds));

        await svc.BackfillFullNamesOnceAsync();
        var marker = cursors.Get(BackfillMarkerName, TestLicenseKey)!;
        marker.LastId.Should().Be(lastIds[^1]);
        marker.UpdatedAt.Should().Be(new DateTimeOffset(2026, 4, 30, 12, 0, 0, TimeSpan.Zero));

        await svc.BackfillFullNamesOnceAsync();

        handler.Requests.Should().HaveCount(10);
        handler.Requests[5].RequestUri!.Query.Should().Contain($"sinceId={lastIds[4]}",
            "ikinci tur ilk turun son satırından devam eder");
    }

    [Fact]
    public async Task BackfillFullNamesOnceAsync_429_turu_durdurur_konum_kaybolmaz()
    {
        var lastIds = new List<Guid>();
        var pages = FullPages(lastIds);
        var calls = 0;
        var (svc, _, cursors, handler) = Build(req => ++calls switch
        {
            1 => pages(req),
            2 => FakeHttpMessageHandler.Empty(429),
            _ => FakeHttpMessageHandler.Json(200, "[]"),
        });

        await svc.BackfillFullNamesOnceAsync();

        handler.Requests.Should().HaveCount(2, "429 turu durdurur — kalan sayfalar denenmez");
        var marker = cursors.Get(BackfillMarkerName, TestLicenseKey)!;
        (marker.Seq ?? 0).Should().BeLessThan(2);
        marker.LastId.Should().Be(lastIds[0], "429'dan önceki sayfanın konumu korunur");

        await svc.BackfillFullNamesOnceAsync();

        handler.Requests[2].RequestUri!.Query.Should().Contain($"sinceId={lastIds[0]}");
        cursors.Get(BackfillMarkerName, TestLicenseKey)!.Seq.Should().Be(2);
    }

    // ── UI freeze fix #1 (2026-05-13): auth failure flag ──────────────────

    [Fact]
    public async Task SyncOnceAsync_sets_LastSyncWasAuthFailure_on_401()
    {
        var (svc, _, _, _) = Build(_ => FakeHttpMessageHandler.Json(401,
            "{\"error\":\"invalid_credentials\",\"message\":\"E-posta veya şifre yanlış\"}"));

        await svc.SyncOnceAsync();

        svc.LastSyncWasAuthFailure.Should().BeTrue();
    }

    [Fact]
    public async Task SyncOnceAsync_clears_LastSyncWasAuthFailure_on_success()
    {
        bool firstCall = true;
        Func<HttpRequestMessage, HttpResponseMessage> responder = _ =>
        {
            if (firstCall)
            {
                firstCall = false;
                return FakeHttpMessageHandler.Json(401,
                    "{\"error\":\"invalid_credentials\",\"message\":\"err\"}");
            }
            return FakeHttpMessageHandler.Json(200, "[]");
        };
        var (svc, _, _, _) = Build(responder);

        await svc.SyncOnceAsync();
        svc.LastSyncWasAuthFailure.Should().BeTrue();

        await svc.SyncOnceAsync();
        svc.LastSyncWasAuthFailure.Should().BeFalse();
    }

    [Fact]
    public async Task SyncOnceAsync_does_not_set_auth_flag_on_network_failure()
    {
        // Generic HttpRequestException ≠ auth failure; flag false kalmalı
        var (svc, _, _, _) = Build(_ => throw new HttpRequestException("dns fail"));

        try { await svc.SyncOnceAsync(); }
        catch { /* network errors propagate, OK */ }

        svc.LastSyncWasAuthFailure.Should().BeFalse();
    }
}
