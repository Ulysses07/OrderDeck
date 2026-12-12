using System.Collections.Concurrent;
using System.Reflection;
using FluentAssertions;
using Hangfire;
using Hangfire.MemoryStorage;
using Hangfire.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

public sealed class BankJobsDiTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public BankJobsDiTests(ApiFactory factory) => _factory = factory;

    /// <summary>Banka anahtarını ezen fabrika: anahtarsız/kısa anahtarlı açılışı sınar; uyarı günlüklerini toplar.</summary>
    private sealed class BankKeyApiFactory : ApiFactory
    {
        private readonly string _hashKey;
        public BankKeyApiFactory(string hashKey) => _hashKey = hashKey;
        public WarningRecorder Log { get; } = new();
        protected override IDictionary<string, string?> ExtraConfig
            => new Dictionary<string, string?> { ["OrderDeck:Bank:HashKey"] = _hashKey };
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureLogging(l => l.AddProvider(Log));
        }
    }

    /// <summary>Uyarı düzeyindeki günlük satırlarını biçimlenmiş metin olarak toplar.</summary>
    private sealed class WarningRecorder : ILoggerProvider
    {
        public ConcurrentQueue<string> Warnings { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Recorder(this);
        public void Dispose() { }

        private sealed class Recorder(WarningRecorder owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning) owner.Warnings.Enqueue(formatter(state, exception));
            }
        }
    }

    [Fact]
    public void Banka_isleri_ve_servisleri_DI_kapsamindan_cozulur()
    {
        using var scope = _factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        sp.GetRequiredService<ObifinPollJob>().Should().NotBeNull();
        sp.GetRequiredService<ObifinAccountRefreshJob>().Should().NotBeNull();
        sp.GetRequiredService<BankDataRetentionJob>().Should().NotBeNull();
        sp.GetRequiredService<BankMatchSweepJob>().Should().NotBeNull();
        sp.GetRequiredService<BankTransferNotifier>().Should().NotBeNull("tarama yeni havale sorularını yayıncıya bildirir");
        sp.GetRequiredService<BankFeedWatchdogJob>().Should().NotBeNull(
            "besleme bekçisi Hangfire kurucusunu (havale okuyucusu ve yönetici uyarısı dahil) DI'dan çözer");
        sp.GetRequiredService<BankPaymentDecisionService>().Should().NotBeNull("sink ve tarama değerlendirmeyi çağırır");
        sp.GetRequiredService<PaymentMatchReconcileJob>().Should().NotBeNull(
            "dekont onayı işi zamanlar; Hangfire kurucusunu (karar servisi dahil, S3b planı Görev 11) DI'dan çözer");
        sp.GetRequiredService<PaymentMatcher>().Should().NotBeNull();
        sp.GetRequiredService<ObifinConnectionService>().Should().NotBeNull();
        sp.GetRequiredService<BankHasher>().Should().NotBeNull("Testing'de HashKey ApiFactory'den gelir");
        sp.GetRequiredService<IObifinClient>().Should().BeOfType<NullObifinClient>("test ortamı Obifin'e bağlanmaz");
        sp.GetRequiredService<IBankTransactionSink>().Should().NotBeNull();
        sp.GetRequiredService<OrderDeck.LicenseServer.Services.Privacy.DataDestructionDigestJob>().Should().NotBeNull();
        sp.GetRequiredService<BankServiceEndPurgeJob>().Should().NotBeNull();
        sp.GetRequiredService<BankConnectionTerminator>().Should().NotBeNull();
        sp.GetRequiredService<BankSubjectRequestService>().Should().NotBeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    public async Task HashKey_yok_ya_da_kisaysa_sunucu_yine_acilir_BankHasher_Turkce_hatayla_duser(int keyLength)
    {
        // Master'a merge = otomatik prod deploy. .env'de eksik bir satır lisans sunucusunu düşürmemeli: banka modülü
        // kapalı açılır, BankHasher'ı isteyen her şey açık bir Türkçe hatayla düşer (admin sayfaları yakalayıp gösterir).
        using var factory = new BankKeyApiFactory(new string('k', keyLength));

        var health = await factory.CreateClient().GetAsync("/healthz");

        health.IsSuccessStatusCode.Should().BeTrue("banka anahtarı yok diye sunucu kapanmaz");
        using var scope = factory.Services.CreateScope();
        var resolve = () => scope.ServiceProvider.GetRequiredService<ObifinPollJob>();
        resolve.Should().Throw<InvalidOperationException>().WithMessage(BankHasher.DisabledMessage);
        scope.ServiceProvider.GetRequiredService<BankSubjectRequestService>().Should()
            .NotBeNull("banka veri talebi anahtarsız da kapatılıp silinir (KVKK yükümlülüğü)");
        BankHasher.DisabledMessage.Should().Be("Banka modülü kapalı: OrderDeck:Bank:HashKey yok ya da 32 bayttan kısa");
        factory.Log.Warnings.Where(w => w.StartsWith(BankHasher.DisabledMessage)).Should().ContainSingle("açılışta tek uyarı")
            .Which.Should().Contain("bank-data-retention", "operatör saklama işinin anahtarsız da koştuğunu görmeli")
            .And.Contain("bank-feed-watchdog", "operatör besleme bekçisinin de zamanlanmadığını görmeli");
    }

    [Fact]
    public void HashKey_gecerliyse_acilis_uyarisi_yok_BankHasher_cozulur()
    {
        using var factory = new BankKeyApiFactory(new string('k', BankHasher.MinKeyBytes));

        using var scope = factory.Services.CreateScope();

        scope.ServiceProvider.GetRequiredService<BankHasher>().Should().NotBeNull();
        factory.Log.Warnings.Should().NotContain(w => w.StartsWith(BankHasher.DisabledMessage));
    }

    [Fact]
    public void Anahtar_gecerliyse_alti_banka_isi_UTC_takvimiyle_kaydolur()
    {
        var storage = new MemoryStorage();

        Program.ScheduleBankJobs(new RecurringJobManager(storage), enabled: true);

        using var connection = storage.GetConnection();
        connection.GetRecurringJobs().Select(j => (j.Id, j.Cron)).Should().BeEquivalentTo(new[]
        {
            ("obifin-poll", "*/5 * * * *"),
            // Çekimle ortak kilit: 5 dakikalık ızgaranın dışında, yoksa her seferinde çekimi bekler.
            ("obifin-accounts", "2 * * * *"),
            // Sink'in kaçırdığı gelen hareketler: saatlik, ızgara ve :02 dışında (hiçbir günlük iş de :07'de koşmaz).
            ("bank-match-sweep", "7 * * * *"),
            // Besleme bekçisi (S3c Karar 7): :07 taramasından sonra; 5 dakikalık ızgara, :02-:05, :13 ve S3d'nin 1-59/5'i dışında.
            ("bank-feed-watchdog", "12 * * * *"),
            // 04:52 eşitlemeden sonra ve 5 dakikalık ızgaranın DIŞINDA: 04:55'te obifin-poll (aynı BankTransactions
            // tablosuna yazar) ve üç */5 iş daha koşar; */15 ise 04:45 ve 05:00'te.
            ("bank-data-retention", "57 4 * * *"),
            // Hizmet sonu + 30 gün silmesi (KVKK K-6): ızgara ve diğer günlük işlerin dışında; çekimle ortak kilit tutar.
            ("bank-service-end-purge", "17 5 * * *"),
        });
        connection.GetRecurringJobs().Should().OnlyContain(j => j.TimeZoneId == "UTC",
            "saatler UTC olarak seçildi (04:52 İYS eşitlemesine göre); sunucu saat dilimine kaymamalı");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Anahtar_gecersizse_Obifin_isleri_kaydolmaz_eskileri_silinir_saklama_isi_yine_kaydolur(bool previouslyEnabled)
    {
        // Önceki açılışta (anahtar varken) kaydolmuş Obifin işleri anahtar kalkınca Hangfire'da kalıp her 5 dakikada bir
        // BankHasher hatasıyla düşmesin; çekim yokken eşleştirme taraması (bank-match-sweep) da kalkar. Saklama işi ise
        // BankHasher istemez ve 30/180 günlük silme KVKK yükümlülüğüdür: anahtar kalksa da zaten saklanmış satırlar için
        // koşmaya devam eder. Besleme bekçisi (bank-feed-watchdog) de anahtarlı daldadır: önceki açılıştan kalan kaydı silinir.
        var storage = new MemoryStorage();
        var manager = new RecurringJobManager(storage);
        if (previouslyEnabled) Program.ScheduleBankJobs(manager, enabled: true);

        Program.ScheduleBankJobs(manager, enabled: false);

        using var connection = storage.GetConnection();
        connection.GetRecurringJobs().Select(j => (j.Id, j.Cron, j.TimeZoneId)).Should().BeEquivalentTo(new[]
        {
            ("bank-data-retention", "57 4 * * *", "UTC"),
            // Hizmet sonu silmesi de KVKK yükümlülüğü; BankHasher istemez.
            ("bank-service-end-purge", "17 5 * * *", "UTC"),
        });
    }

    [Fact]
    public void Bekci_yeniden_denemez_ve_kendi_kilidini_tutar()
    {
        // Kaçırılan koşu bir saat sonra zaten yeniden koşar; yeniden deneme aynı e-postayı tekrar gönderebilirdi. Kendi kilidi
        // var: iki koşu aynı lisans × nedeni aynı anda gönderip işaretlemesin.
        typeof(BankFeedWatchdogJob).GetCustomAttribute<AutomaticRetryAttribute>()!.Attempts.Should().Be(0);
        typeof(BankFeedWatchdogJob).GetCustomAttribute<DisableConcurrentExecutionAttribute>()!.Resource
            .Should().Be(BankFeedWatchdogJob.LockResource).And.Be("bank-feed-watchdog");
    }

    [Fact]
    public void Ham_kayit_saklama_suresi_yapilandirmayla_30_gun()
    {
        // Prod'daki süre sınıf varsayılanından değil appsettings.json'daki OrderDeck:Bank bölümünden gelir (Program.cs): orada
        // 90 kalsaydı ya da geri dönseydi saklama testleri (sınıf varsayılanıyla) yeşil kalır, prod 90 gün saklardı (KVKK Ö-2,
        // karar 5).
        _factory.Services.GetRequiredService<IOptions<BankOptions>>().Value.RawJsonRetentionDays
            .Should().Be(30, "politikadaki ham kayıt süresi 30 gün");
    }

    [Fact]
    public void Saklama_tablosunun_kalan_sureleri_yapilandirmayla_politikadaki_gibi()
    {
        // Aynı gerekçe (yukarıdaki test): prod'daki süreler sınıf varsayılanından değil appsettings.json'dan gelir; oradaki
        // değer politikadan saparsa saklama testleri yeşil kalır, prod başka süreyle siler (KVKK K-6, Ö-14, karar 1 ve 5).
        // IBAN durumu (12 ay) ve karar olayı (24 ay) spes/plan süresidir (S4 planı Karar 13): politikada henüz yok (T1).
        var o = _factory.Services.GetRequiredService<IOptions<BankOptions>>().Value;
        (o.UnmatchedDescriptionRetentionDays, o.TransactionRetentionDays, o.IbanMemoryRetentionMonths, o.MinDaysAfterFetch,
                o.IbanStateRetentionMonths, o.DecisionEventRetentionMonths)
            .Should().Be((30, 180, 12, 7, 12, 24));
    }

    [Fact]
    public void Varsayilan_dislama_listesi_yalniz_CCP_yapilandirma_yinelemez()
    {
        // .NET bağlayıcısı dizi varsayılanının üstüne yazmaz, SONUNA ekler: appsettings.json'da da CCP dursaydı liste
        // [CCP, CCP] olurdu ve dosya "CCP yapılandırmadan çıkarılabilir" izlenimi verirdi.
        _factory.Services.GetRequiredService<IOptions<BankOptions>>().Value.ExcludedTransactionCodes
            .Should().Equal("CCP");
    }

    [Theory]
    [InlineData(7, 7)]
    [InlineData(0, 40)]
    public void Obifin_istemcisi_yonlendirme_izlemez_kimlik_basliklarini_loglamaz_zaman_asimi_ayardan(int configured, int expected)
    {
        // Kimlik (KullaniciAdi/Sifre/APIKey) özel başlıkta gider; .NET yönlendirmede yalnız Authorization'ı düşürür,
        // bunları yönlendirme hedefine taşırdı. Aynı başlıklar HttpClient günlüğüne de düşmemeli. Çerez de tutulmaz:
        // havuzlanan birincil işleyici tek CookieContainer'ı tüm kiracıların istemcileriyle paylaşır.
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<ObifinOptions>(o => o.TimeoutSeconds = configured);
        Program.AddObifinHttpClient(services);
        using var sp = services.BuildServiceProvider();
        var name = typeof(IObifinClient).Name;

        sp.GetRequiredService<IObifinClient>().Should().BeOfType<ObifinClient>();
        sp.GetRequiredService<IHttpClientFactory>().CreateClient(name).Timeout.Should().Be(TimeSpan.FromSeconds(expected));
        var options = sp.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(name);
        foreach (var header in new[] { "KullaniciAdi", "Sifre", "APIKey" })
            options.ShouldRedactHeaderValue(header).Should().BeTrue($"{header} günlüğe açık yazılmaz");
        HttpMessageHandler handler = sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
        while (handler is DelegatingHandler delegating) handler = delegating.InnerHandler!;
        var primary = handler.Should().BeOfType<HttpClientHandler>().Which;
        primary.AllowAutoRedirect.Should().BeFalse();
        primary.UseCookies.Should().BeFalse("bir kiracının oturum çerezi sonraki kiracının isteğine taşınmamalı");
    }
}
