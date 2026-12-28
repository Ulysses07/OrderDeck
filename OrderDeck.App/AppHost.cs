using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using OrderDeck.App.Services;
using OrderDeck.App.Services.IntakeForm;
using OrderDeck.Chat.Bridge;
using OrderDeck.Chat.Ingestors;
using OrderDeck.Core;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Chat;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Labeling;
using OrderDeck.Licensing;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Backup;
using OrderDeck.Licensing.Services;
using OrderDeck.Licensing.Storage;
using OrderDeck.Licensing.Trial;
using OrderDeck.Overlay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Extensions.Logging;

namespace OrderDeck.App;

public sealed class AppHost : IDisposable
{
    public IServiceProvider Services { get; }
    private readonly Serilog.ILogger _serilog;

    public AppHost()
    {
        AppPaths.EnsureDirectoriesExist();

        // İLK İŞ — veritabanının açılış durumunu ölç. Bu ctor'un sonundaki
        // MigrationRunner.Run() dosyayı yaratıp şemayı kuruyor, yani bu
        // satırdan sonra "DB yok mu" sorusunun cevabı kalıcı olarak hayır
        // oluyor. Açılış akışı (StartupFlow) ctor'dan SONRA koştuğu için
        // ölçümü kendisi yapamaz; bulut yedeği önerisi bu yakalanmış
        // gerçeğe bakıyor. Gerekçenin tamamı BootDatabaseState'te.
        // Buranın üstünde yalnızca klasör yaratma var, DB'ye dokunmuyor.
        var bootDatabaseState = Startup.BootDatabaseState.Capture(AppPaths.DatabaseFile);

        _serilog = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .WriteTo.Console()
            .WriteTo.File(
                Path.Combine(AppPaths.LogsFolder, "log-.txt"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext} {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(_ => new SerilogLoggerFactory(_serilog, dispose: false));
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));

        // Settings + time
        services.AddSingleton(sp => new SettingsStore(
            AppPaths.SettingsFile, sp.GetRequiredService<ILogger<SettingsStore>>()));
        services.AddSingleton(sp => sp.GetRequiredService<SettingsStore>().Load());
        services.AddSingleton<IClock, SystemClock>();

        // Storage
        // Örnek olarak kaydediliyor (fabrika DEĞİL): değeri ctor'un başında
        // ölçüldü, tembel bir fabrika onu migration'dan sonra ölçerdi.
        services.AddSingleton(bootDatabaseState);
        services.AddSingleton<IDbConnectionFactory>(_ => new SqliteConnectionFactory(AppPaths.DatabaseFile));
        services.AddSingleton<MigrationRunner>();
        services.AddSingleton<SessionRepository>();
        services.AddSingleton<CustomerRepository>();
        // U13: ödeme akışındaki müşteriler — TEK paylaşılan örnek. Senkron deposu ile
        // PaymentRequestService aynı kümeyi görmeli; ikinci bir örnek öbürünün kirasını
        // görmez ve U13 sessizce çalışmaz (CustomerSyncDiTests denetler).
        services.AddSingleton<CustomerBusySet>();
        // Çoklu bilgisayar senkronunun müşteri deposu (Bölüm C): gönderim okuması, sunucu
        // satırını uygulama, Id taşıma. Kurucusu kümeyi DI'dan alır.
        services.AddSingleton<CustomerSyncRepository>();
        services.AddSingleton<LabelRepository>();
        services.AddSingleton<PaymentRepository>();
        // R2-01..04: bakiye düşümünün kalıcı ödeme işi (PaymentRequestService). Somut tip de aynı örnek: ödeme
        // geçmişi geri doldurması (W3-06) işleri rowid sırasıyla okur.
        services.AddSingleton<PaymentJobRepository>();
        services.AddSingleton<IPaymentJobStore>(sp => sp.GetRequiredService<PaymentJobRepository>());
        // Stok Faz 1b: sunucu katalogunun salt-okunur replikası ve kapak
        // fotoğrafı önbelleği. Tek yazarı CatalogSyncService.
        services.AddSingleton<CatalogReplicaRepository>();
        services.AddSingleton<StockBalanceRepository>();
        // R6-04: sync imleçleri veriyle aynı SQLite dosyasında (göç 038).
        services.AddSingleton<SyncCursorRepository>();
        // R10-D04: ödeme hesabının son başarılı gönderimi kalıcı (göç 041).
        services.AddSingleton<PaymentAccountSyncStateRepository>();
        services.AddSingleton<OrderDeck.Core.Catalog.StockBalanceProvider>();
        // Yayın kodu çözümleyicisi: kod kutusu da sipariş akışı da AYNI örneği
        // kullanmalı, yoksa kartta görünen varyantlarla çekmecede seçilebilen
        // değerler ayrışabilir.
        services.AddSingleton<BroadcastCodeResolver>();
        services.AddSingleton<CatalogPhotoCache>();
        // Satış senkronu W3 (spec 2026-10-13 §6.2, Y4): kargo eşiği ve ücretinin TEK okuma noktası — mod Off'ta CANLI
        // AppSettings örneği, mod On'da lisans geneli ayarın önbelleği (SalesSyncState). Tek örnek; okuyucular (ödeme
        // isteği, #508 planı, dekont eşleştirmesi, eşik değerlendirmesi, dekont ekranı) bunu alır (CustomerSyncDiTests
        // denetler). sales/hello'nun bildirdiği değer ve disable turunun kopyası bilerek yerel ayarda kalır. Satış durumu
        // deposunun kaydı aşağıda (satış senkronu bloğu).
        services.AddSingleton<IShippingSettingsProvider>(sp => new ShippingSettingsProvider(
            sp.GetRequiredService<SalesSyncStateRepository>(),
            sp.GetRequiredService<AppSettings>()));

        // Kargo PR C: dekont eşleştirme servisi (LabelRepository + kargo ayarı sağlayıcısı).
        // UI entegrasyonu PR D'de (dekont formu/customer picker + kargo yönergesi).
        services.AddSingleton<OrderDeck.Core.Payments.PaymentMatcherService>(sp =>
            new OrderDeck.Core.Payments.PaymentMatcherService(
                sp.GetRequiredService<LabelRepository>(),
                sp.GetRequiredService<IShippingSettingsProvider>()));

        // Kümülatif kargo PR-B/C: Shipment persistence + iş kuralları servisi.
        // ShipmentService DekontEkleViewModel'a inject edilir; payment onayı
        // sonrası kümülatif eşik check + eşik çekmecesi akışını yönetir.
        services.AddSingleton<OrderDeck.Core.Storage.Repositories.ShipmentRepository>();
        services.AddSingleton<OrderDeck.Core.Sales.ShipmentService>(sp =>
            new OrderDeck.Core.Sales.ShipmentService(
                sp.GetRequiredService<OrderDeck.Core.Storage.Repositories.ShipmentRepository>(),
                sp.GetRequiredService<LabelRepository>(),
                sp.GetRequiredService<CustomerRepository>(),
                sp.GetRequiredService<IShippingSettingsProvider>()));

        // Domain
        services.AddSingleton<StreamSessionService>();
        services.AddSingleton<CustomerService>();
        services.AddSingleton<LabelService>();

        // Giveaway (Phase 2b)
        services.AddSingleton<GiveawayRepository>();
        services.AddSingleton<GiveawayDrawer>();
        services.AddSingleton<GiveawayService>();
        services.AddSingleton<ViewModels.GiveawayBannerViewModel>();

        // Chat plumbing
        // 500-message ring sized for the heaviest realistic load: ~30 msg/sec
        // peak across all four platforms (IG + TT + FB + YT) gives ~16 seconds
        // of scroll-back even at the worst spike, which is enough for the
        // auctioneer to catch a missed mention. 200 was sized for a single
        // platform Live and started dropping mid-product-shows.
        services.AddSingleton<IChatBus>(sp => new ChatBus(
            ringBufferSize: 500,
            log: sp.GetRequiredService<ILogger<ChatBus>>()));
        // SpamFilter pulls its rule toggles from the live AppSettings via Func
        // so changes from the Settings dialog take effect immediately without
        // a service restart.
        services.AddSingleton<SpamFilter>(sp =>
            new SpamFilter(() => sp.GetRequiredService<AppSettings>().SpamFilter));
        // Tüm platformların canlı izleyici sayısını toplayan tek nokta;
        // köprü (IG/TT/FB) ve YouTube scraper yazar, WPF üst barı okur.
        services.AddSingleton<ViewerCountTracker>();

        // "Sohbeti yenile" (tasarım 2026-11-24 §5.2, §5.4). İkisi de TEKİL olmalı ve
        // köprü, üç sohbet servisi ve kabuk AYNI örnekleri almalı (hepsinde isteğe
        // bağlı parametre: kayıt eksikse sessizce null düşer, düğme "çalışır" ama
        // kimse dinlemez, şerit boş kalır; testi ChatStatusDiTests).
        //   - ChatReconnectSignal: kabuk basar, servisler dinler.
        //   - ChatSourceMonitor: YouTube, Facebook ve köprü (TikTok) yazar, kabuk okur.
        //     Yeni yayın oturumunda "bu oturumda bağlıydı" bilgisi sıfırlanır; yoksa dün
        //     gece yayın yapılan platform bu gece hiç açılmadan "yayın kesildi" görünür.
        services.AddSingleton<ChatReconnectSignal>();
        services.AddSingleton(sp =>
        {
            var monitor = new ChatSourceMonitor();
            sp.GetRequiredService<StreamSessionService>().SessionStarted += (_, _) => monitor.ResetSession();
            return monitor;
        });

        services.AddSingleton(sp => new ExtensionBridgeServer(
            sp.GetRequiredService<IChatBus>(),
            port: 4748,
            log: sp.GetRequiredService<ILogger<ExtensionBridgeServer>>(),
            trialProbe: sp.GetRequiredService<LicenseService>(),
            spamFilter: sp.GetRequiredService<SpamFilter>(),
            viewers: sp.GetRequiredService<ViewerCountTracker>(),
            sources: sp.GetRequiredService<ChatSourceMonitor>(),
            reconnect: sp.GetRequiredService<ChatReconnectSignal>()));
        services.AddSingleton<ChatBridgeIngestor>();

        // Phase 5c — YouTube canlı sohbet. Tek yol: resmi gRPC streamList
        // ingestor'ı (InnerTube scraper'ı ve /live sayfasını kazıyan resolver
        // 2026-08-01'de kota 760k/gün onaylanınca kaldırıldı). Idle when
        // AppSettings.YouTubeChannelHandle is unset; honors trial-mode the same
        // way the extension bridge does. Named client IHttpClientFactory'de:
        // handler havuzunu o sahiplenir, uzun yayınlarda soket sızıntısı olmaz.
        services.AddHttpClient(
            OrderDeck.Chat.Ingestors.YouTube.YouTubeOfficialChatHostedService.HttpClientName,
            c => c.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = 5,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
            });

        // Handle → aktif yayın çözümlemesi liveBroadcasts.list ile yapılır ve
        // OAuth ister; delegate olarak geçiliyor ki OrderDeck.Chat'in platform
        // -agnostik hosted service'i Windows-only moderation service'e bağlanmasın.
        services.AddHostedService(sp =>
            new OrderDeck.Chat.Ingestors.YouTube.YouTubeOfficialChatHostedService(
                () => sp.GetRequiredService<AppSettings>(),
                sp.GetRequiredService<IChatBus>(),
                sp.GetRequiredService<ILoggerFactory>(),
                trialProbe: sp.GetRequiredService<LicenseService>(),
                spamFilter: sp.GetRequiredService<SpamFilter>(),
                sessions: sp.GetRequiredService<StreamSessionService>(),
                httpFactory: sp.GetRequiredService<IHttpClientFactory>(),
                viewers: sp.GetRequiredService<ViewerCountTracker>(),
                // Sohbet döngüsü Google izin sayfasını açmaz: arama önce hesabın
                // bağlı olup olmadığına tarayıcı açmadan bakar.
                broadcastLookup: (fresh, ct) => sp
                    .GetRequiredService<OrderDeck.Chat.YouTube.YouTubeModerationService>()
                    .LookupActiveBroadcastAsync(fresh, ct),
                reconnect: sp.GetRequiredService<ChatReconnectSignal>(),
                sources: sp.GetRequiredService<ChatSourceMonitor>()));

        // Phase 5d — YouTube OAuth + moderation. The data store sits in a
        // dedicated subfolder so we can wipe it on disconnect without
        // touching unrelated state.
        services.AddSingleton<Google.Apis.Util.Store.IDataStore>(_ =>
            new OrderDeck.Chat.YouTube.EncryptedYouTubeTokenStore(
                Path.Combine(AppPaths.DataFolder, "youtube-tokens")));
        services.AddSingleton<OrderDeck.Chat.YouTube.YouTubeOAuthService>(sp =>
            new OrderDeck.Chat.YouTube.YouTubeOAuthService(
                () => sp.GetRequiredService<AppSettings>(),
                sp.GetRequiredService<Google.Apis.Util.Store.IDataStore>(),
                sp.GetRequiredService<ILogger<OrderDeck.Chat.YouTube.YouTubeOAuthService>>()));
        services.AddSingleton<OrderDeck.Chat.YouTube.YouTubeModerationService>();

        // Facebook Live (2026-06-25). Mirrors the YouTube setup but:
        //  - Token store is typed (single DPAPI blob, no IDataStore indirection)
        //    because we own the OAuth flow end-to-end.
        //  - Ingest path is SSE on streaming-graph.facebook.com (push, not polling)
        //    so the "stream" named client gets InfiniteTimeSpan at use-site.
        services.AddHttpClient(
            OrderDeck.Chat.Ingestors.Facebook.FacebookChatHostedService.ResolverClientName,
            c => c.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        services.AddHttpClient(
            OrderDeck.Chat.Ingestors.Facebook.FacebookChatHostedService.StreamClientName,
            c =>
            {
                // Long-lived SSE — the hosted service further overrides this
                // to InfiniteTimeSpan on the resolved instance.
                c.Timeout = TimeSpan.FromMinutes(10);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(15),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
                ConnectTimeout = TimeSpan.FromSeconds(15),
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
            });

        // Instagram canlı yorum polling'i (2026-08-05). Facebook'un SSE'sinden
        // farklı: saniyede ~1 kısa istek. Bu yüzden ayrı named client — bağlantı
        // havuzu sıcak kalsın, her poll'da yeni TCP el sıkışması olmasın.
        services.AddHttpClient(
            OrderDeck.Chat.Ingestors.Instagram.InstagramChatHostedService.HttpClientName,
            c => c.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                // Poll aralığı 1sn; havuzu 10 dakika açık tut ki her istekte
                // yeniden bağlanmayalım.
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = 4,
            });

        services.AddSingleton<OrderDeck.Chat.Facebook.EncryptedFacebookTokenStore>(_ =>
            new OrderDeck.Chat.Facebook.EncryptedFacebookTokenStore(
                Path.Combine(AppPaths.DataFolder, "facebook-tokens")));
        // OAuth service: its own HttpClient (not pooled) because the OAuth +
        // page-listing calls are bursty and short-lived; reusing a 10-minute
        // pooled client buys nothing.
        services.AddSingleton<OrderDeck.Chat.Facebook.FacebookOAuthService>(sp =>
            new OrderDeck.Chat.Facebook.FacebookOAuthService(
                () => sp.GetRequiredService<AppSettings>(),
                sp.GetRequiredService<OrderDeck.Chat.Facebook.EncryptedFacebookTokenStore>(),
                // Yapılandırma + code→token takası lisans sunucusundan geçiyor;
                // App Secret bu binary'de yok.
                sp.GetRequiredService<LicenseApiClient>(),
                new HttpClient { Timeout = TimeSpan.FromSeconds(30) },
                sp.GetRequiredService<ILogger<OrderDeck.Chat.Facebook.FacebookOAuthService>>()));
        services.AddSingleton<OrderDeck.Chat.Facebook.FacebookModerationService>(sp =>
            new OrderDeck.Chat.Facebook.FacebookModerationService(
                sp.GetRequiredService<OrderDeck.Chat.Facebook.FacebookOAuthService>(),
                new HttpClient { Timeout = TimeSpan.FromSeconds(15) },
                sp.GetRequiredService<ILogger<OrderDeck.Chat.Facebook.FacebookModerationService>>()));
        services.AddHostedService(sp =>
            new OrderDeck.Chat.Ingestors.Facebook.FacebookChatHostedService(
                () => sp.GetRequiredService<AppSettings>(),
                sp.GetRequiredService<OrderDeck.Chat.Facebook.FacebookOAuthService>(),
                sp.GetRequiredService<IChatBus>(),
                sp.GetRequiredService<ILoggerFactory>(),
                trialProbe: sp.GetRequiredService<LicenseService>(),
                spamFilter: sp.GetRequiredService<SpamFilter>(),
                sessions: sp.GetRequiredService<StreamSessionService>(),
                httpFactory: sp.GetRequiredService<IHttpClientFactory>(),
                reconnect: sp.GetRequiredService<ChatReconnectSignal>(),
                sources: sp.GetRequiredService<ChatSourceMonitor>()));

        // Instagram canlı yorumları — resmi Graph API. Facebook OAuth
        // servisini paylaşıyor (IG erişimi Sayfa token'ı üzerinden gidiyor;
        // ayrı bir IG oturumu yok). Artık varsayılan yol: uzantıda Instagram
        // kalmadı, deneme sürümü dahil tek IG kaynağı bu servis.
        // Hesap sağlığı izleyicisi tekil: servis yazar, kabuk (MainShellViewModel'in isteğe bağlı parametresi)
        // AYNI örneği okur.
        services.AddSingleton<OrderDeck.Chat.Ingestors.Instagram.InstagramHealthMonitor>();
        services.AddHostedService(sp =>
            new OrderDeck.Chat.Ingestors.Instagram.InstagramChatHostedService(
                sp.GetRequiredService<OrderDeck.Chat.Facebook.FacebookOAuthService>(),
                sp.GetRequiredService<IChatBus>(),
                sp.GetRequiredService<ILoggerFactory>(),
                spamFilter: sp.GetRequiredService<SpamFilter>(),
                sessions: sp.GetRequiredService<StreamSessionService>(),
                httpFactory: sp.GetRequiredService<IHttpClientFactory>(),
                health: sp.GetRequiredService<OrderDeck.Chat.Ingestors.Instagram.InstagramHealthMonitor>(),
                reconnect: sp.GetRequiredService<ChatReconnectSignal>()));

        // Overlay
        services.AddSingleton(sp => new OverlayHost(
            sp.GetRequiredService<IChatBus>(),
            sp.GetRequiredService<GiveawayService>(),
            port: sp.GetRequiredService<AppSettings>().OverlayPort,
            log: sp.GetRequiredService<ILogger<OverlayHost>>(),
            audioProvider: () =>
            {
                var s = sp.GetRequiredService<SettingsStore>().Load().GiveawayAnimation;
                return new GiveawayAudioSnapshot(s.Volume, s.MutedMode);
            }));

        // Printing
        services.AddSingleton<LabelPrinter>(sp =>
        {
            var customers = sp.GetRequiredService<CustomerRepository>();
            return new LabelPrinter(
                sp.GetRequiredService<AppSettings>(),
                sp.GetRequiredService<ILogger<LabelPrinter>>(),
                // Görünen adı olmayan YouTube etiketinin kâğıdına kanal kimliği yerine Ad Soyad basılır
                // (ortak sözleşme 2026-12-19); o da yoksa yer tutucu. Çekiliş etiketinin müşteri Id'si
                // yoktur: platform + kullanıcı adıyla bulunur.
                fullNameOf: label => (string.IsNullOrEmpty(label.CustomerId)
                    ? customers.FindByPlatformAndUsername(label.Platform, label.Username)
                    : customers.GetById(label.CustomerId))?.FullName);
        });
        services.AddSingleton<ILabelPrinter>(sp => sp.GetRequiredService<LabelPrinter>());
        // Barkod etiketi ayrı bir sınıf (yükü farklı), ILabelPrinter'a bağlanmıyor.
        services.AddSingleton<BarcodeLabelPrinter>(sp => new BarcodeLabelPrinter(
            sp.GetRequiredService<AppSettings>(),
            sp.GetRequiredService<ILogger<BarcodeLabelPrinter>>()));

        // Animation catalog client (Task 20)
        services.AddSingleton<Services.AnimationCatalogClient>(sp => new Services.AnimationCatalogClient(
            new System.Net.Http.HttpClient(),
            sp.GetRequiredService<AppSettings>().OverlayPort));

        // ViewModels
        services.AddSingleton<ViewModels.ProductCardViewModel>();
        services.AddSingleton<ViewModels.MainShellViewModel>();
        services.AddTransient<ViewModels.StreamReportViewModel>();
        services.AddTransient<ViewModels.PeriodReportViewModel>();
        services.AddTransient<ViewModels.SettingsViewModel>();
        services.AddTransient<ViewModels.StreamHistoryViewModel>();
        services.AddTransient<ViewModels.BlacklistViewModel>();

        // Rapor/geçmiş/kara liste/ayarlar pencereleri Faz 3'te sayfaya
        // dönüştü; sayfalar DI'dan ÇÖZÜLMÜYOR (fabrika + yukarıdaki ViewModel
        // kaydı yeterli), o yüzden buradan düştüler.

        // Customer center (Phase 3a)
        services.AddTransient<ViewModels.CustomerDetailViewModel>();
        services.AddTransient<ViewModels.CustomerSearchViewModel>();
        // CustomerSearchDialog / CustomerDetailDialog Faz 3'te çekmeceye döndü;
        // çekmeceler DI'dan ÇÖZÜLMÜYOR (fabrika + yukarıdaki ViewModel kaydı
        // yeterli).

        // Shopper destek talepleri (forgot-password fallback)
        services.AddTransient<ViewModels.SupportRequestsViewModel>();

        // Toplu SMS (yayıncı kampanya gönderimi + geçmiş)
        services.AddTransient<ViewModels.BulkSmsViewModel>();

        // Yayıncının müşteri kartından girdiği SMS reddi (İYS): yerel kuyruk (Settings satırları), gönderim
        // servisi ve 60 sn'lik arka plan turu. Servis TEK örnek: kart ve arka plan aynı tur kilidini görür, aynı
        // kalem iki kez gitmez. Kartın kurucu parametresi isteğe bağlı — kayıt unutulursa SMS satırı sessizce
        // görünmez (SmsRevocationDiTests).
        services.AddSingleton<SmsRevocationQueueRepository>();
        services.AddSingleton<Services.Sms.SmsRevocationService>();
        services.AddHostedService<Services.Sms.SmsRevocationPushHostedService>();

        // Phase 4g — payment infrastructure
        services.AddSingleton<WhatsAppMessageBuilder>();
        services.AddSingleton<IUrlLauncher, ProcessUrlLauncher>();
        services.AddSingleton<PaymentRequestService>();
        services.AddSingleton<IDialogService, WpfDialogService>();

        // Basılanlar sekmesi + fiyat düzeltme (K1–K7, 2026-10-12): düzeltmenin ödeme tarafı (teslim
        // edilmiş isteği değişen kişiler, düzeltilmiş isteği gönder) ve rapordan sekmeye geçiş.
        // W3-10 (spec 2026-10-13 §6.4 "Teslim kayıtlarının okunması"): mod On'da rozetler ve "ödendi, fark" planı başka
        // bilgisayarların ödeme kayıtlarını da sayar — tekil önbellek (yalnız mod On, yükleme başına istek bütçesi); satış
        // akışından değişiklik inince ve ödeme kaydı (finish dahil) sunucuya geçince geçersizleşir: AYNI akış servisi ve TEK
        // ödeme kaydı göndericisi.
        services.AddSingleton(sp => new Services.Sync.RemotePaymentRecords(
            sp.GetRequiredService<LicenseApiClient>(),
            sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>(),
            sp.GetRequiredService<SalesSyncStateRepository>(),
            sp.GetRequiredService<ReplicaIdentityRepository>(),
            sp.GetRequiredService<PendingPaymentRecordRepository>(),
            sp.GetRequiredService<ILogger<Services.Sync.RemotePaymentRecords>>(),
            sp.GetRequiredService<Services.Sync.SalesChangesPullService>(),
            sp.GetRequiredService<Services.Sync.PaymentRecordSender>()));
        services.AddSingleton<Services.PriceCorrection.CorrectedPaymentRequests>(sp =>
            new Services.PriceCorrection.CorrectedPaymentRequests(
                sp.GetRequiredService<CustomerRepository>(),
                sp.GetRequiredService<LabelRepository>(),
                sp.GetRequiredService<IPaymentJobStore>(),
                sp.GetRequiredService<IShippingSettingsProvider>(),
                sp.GetRequiredService<PaymentRequestService>(),
                sp.GetRequiredService<Services.Sync.RemotePaymentRecords>()));
        services.AddSingleton<Services.PriceCorrection.PrintedLabelsNavigator>();

        // Faz 2 — çekmece altyapısı. TEK örnek iki rolde: DrawerHost'un
        // bağlandığı yığın ve ViewModel'lere verilen servis. İki ayrı kayıt
        // olsaydı host boş bir yığına bakardı.
        services.AddSingleton<Services.Drawers.DrawerStack>();
        services.AddSingleton<Services.Drawers.IDrawerService>(
            sp => sp.GetRequiredService<Services.Drawers.DrawerStack>());

        // Faz 3 — sayfa altyapısı. Aynı "tek örnek iki rolde" kuralı geçerli:
        // PageHost'un bağlandığı yığın ile ViewModel'lere verilen servis aynı
        // nesne olmalı.
        services.AddSingleton<Services.Pages.PageStack>();
        services.AddSingleton<Services.Pages.IPageService>(
            sp => sp.GetRequiredService<Services.Pages.PageStack>());

        // Shortcuts (Phase 3b-1)
        services.AddSingleton<OrderDeck.Core.Shortcuts.ShortcutRegistry>();
        services.AddSingleton<OrderDeck.App.Shortcuts.ShortcutBinder>();
        services.AddTransient<ViewModels.ShortcutsTabViewModel>();

        // Licensing (Phase 4b)
        var licensingOptions = BuildLicensingOptions();
        services.AddSingleton(Options.Create(licensingOptions));
        services.AddSingleton<IHardwareIdProvider, HardwareIdProvider>();
        services.AddSingleton<EncryptedStore>();
        services.AddSingleton(sp => new AuthStore(
            sp.GetRequiredService<EncryptedStore>(), AppPaths.AuthFile));
        services.AddSingleton(sp => new LicenseStateStore(
            sp.GetRequiredService<EncryptedStore>(), AppPaths.LicenseFile));
        AddLicensingHttpClients(services);
        services.AddSingleton<LoginService>();
        services.AddSingleton<LicenseService>();
        // TokenRefresher must be a singleton so its single-flight gate is shared
        // across every HTTP path that triggers a 401 (BackupClient, LicenseApiClient).
        services.AddSingleton<TokenRefresher>();
        services.AddHostedService<HeartbeatHostedService>();

        // Velopack güncelleme sorusu TEK örnek: açılış (App.OnStartup) ve satış komutunun client-update-required'ı
        // (spec 2026-10-13 §5.3) aynı soruyu açar; sürerken ikinci çağrı yenisini açmaz.
        services.AddSingleton<Services.IAppUpdatePrompt, Services.VelopackUpdatePrompt>();

        // Phase 5a — cloud backup
        services.AddTransient<BearerAuthHandler>();
        services.AddHttpClient<IBackupClient, BackupClient>((sp, http) =>
        {
            var opt = sp.GetRequiredService<IOptions<LicensingOptions>>().Value;
            http.BaseAddress = new Uri(opt.ServerBaseUrl);
            http.Timeout = TimeSpan.FromSeconds(opt.RequestTimeoutSeconds);
        }).AddHttpMessageHandler<BearerAuthHandler>()
          .AddStandardResilienceHandler();  // same resilience profile for backup uploads
        services.AddSingleton<BackupService>(sp =>
            new BackupService(
                AppPaths.DatabaseFile,
                sp.GetRequiredService<IBackupClient>(),
                sp.GetRequiredService<ILogger<BackupService>>()));
        services.AddSingleton<RestoreService>(sp =>
            new RestoreService(
                AppPaths.DatabaseFile,
                sp.GetRequiredService<IBackupClient>(),
                sp.GetRequiredService<ILogger<RestoreService>>()));
        services.AddHostedService(sp =>
            new RestoreRecoveryService(
                AppPaths.DatabaseFile,
                sp.GetRequiredService<ILogger<RestoreRecoveryService>>()));

        // Licensing — Trial (Phase 4c)
        services.AddSingleton<HkcuTrialStorage>();
        services.AddSingleton<ProgramDataTrialStorage>(sp =>
        {
            var opt = sp.GetRequiredService<IOptions<LicensingOptions>>().Value;
            return new ProgramDataTrialStorage(opt.TrialProgramDataPath,
                sp.GetRequiredService<ILogger<ProgramDataTrialStorage>>());
        });
        services.AddSingleton<LocalAppDataTrialStorage>(sp =>
            new LocalAppDataTrialStorage(
                sp.GetRequiredService<EncryptedStore>(),
                AppPaths.TrialFile));
        services.AddSingleton<ITrialStorage>(sp => new CompositeTrialStorage(
            sp.GetRequiredService<HkcuTrialStorage>(),
            sp.GetRequiredService<ProgramDataTrialStorage>(),
            sp.GetRequiredService<LocalAppDataTrialStorage>(),
            sp.GetRequiredService<ILogger<CompositeTrialStorage>>()));
        services.AddSingleton<TrialService>(sp => new TrialService(
            sp.GetRequiredService<ITrialStorage>(),
            sp.GetRequiredService<IHardwareIdProvider>(),
            sp.GetRequiredService<IOptions<LicensingOptions>>(),
            () => DateTimeOffset.UtcNow,
            sp.GetRequiredService<ILogger<TrialService>>()));

        // Intake form sync (Phase 4f). R9-D02: imleç SyncCursor tablosunda.
        // U14: form işleme müşteri akışının TEK izleyicisinden ilk tam yetişmeyi bekler.
        services.AddSingleton<IntakeFormSyncService>(sp => new IntakeFormSyncService(
            sp.GetRequiredService<LicenseApiClient>(),
            sp.GetRequiredService<CustomerRepository>(),
            sp.GetRequiredService<SyncCursorRepository>(),
            sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>(),
            sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<ILogger<IntakeFormSyncService>>(),
            sp.GetRequiredService<Services.Sync.SyncStatusTracker>()));
        services.AddHostedService<IntakeFormSyncHostedService>();

        // Payment sync (PR B): WPF outbox push + reverse pull (mobile onay/red).
        // R9-D02: pull imleci SyncCursor tablosunda ("payment-decision-in").
        services.AddSingleton<Services.Sync.ICurrentLicenseProvider, Services.Sync.CurrentLicenseProvider>();
        services.AddSingleton<Services.Sync.PaymentSyncService>(sp => new Services.Sync.PaymentSyncService(
            sp.GetRequiredService<LicenseApiClient>(),
            sp.GetRequiredService<PaymentRepository>(),
            sp.GetRequiredService<SyncCursorRepository>(),
            sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>(),
            sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<ILogger<Services.Sync.PaymentSyncService>>(),
            sp.GetRequiredService<Services.Sync.SyncStatusTracker>()));
        services.AddHostedService<Services.Sync.PaymentSyncHostedService>();

        // Kümülatif kargo Shipment sync (PR-D, 2026-05-13). Satış senkronu W2 (spec 2026-10-13 §7.1): mod On'da
        // dosya sunucunun — servis yerel kipi okur ve o kipte hiç istek göndermez.
        services.AddSingleton<Services.Sync.ShipmentSyncService>(sp => new Services.Sync.ShipmentSyncService(
            sp.GetRequiredService<LicenseApiClient>(),
            sp.GetRequiredService<OrderDeck.Core.Storage.Repositories.ShipmentRepository>(),
            sp.GetRequiredService<SettingsStore>(),
            sp.GetRequiredService<AppSettings>(),
            sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>(),
            sp.GetRequiredService<Services.Sync.SalesSyncEnvelope>(),
            sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<ILogger<Services.Sync.ShipmentSyncService>>(),
            sp.GetRequiredService<Services.Sync.SyncStatusTracker>(),
            sp.GetRequiredService<SalesSyncStateRepository>()));
        services.AddHostedService<Services.Sync.ShipmentSyncHostedService>();

        // Session + Order sync (PR siparis-sync 2026-05-13). Satış senkronu W1-06: etiketler v2 zarfıyla (aynı
        // SalesSyncEnvelope örneği — hello'nun başarısını o tutar), bütün tur tek gönderim kapısından. W1-07:
        // devir kapısı TEK örnek — kapanış gönderimi, geri doldurma ve W2'nin düzenleme yönlendiricisi aynı
        // kilitleri görmeli.
        // W1-08: v2 yanıtının ignored/rejected satırlarını (current) yerele uygulayan Core yazıcısı.
        services.AddSingleton<OrderDeck.Core.Sessions.HandoverGate>();
        services.AddSingleton<OrderDeck.Core.Sales.SalesPushApply>();
        services.AddSingleton<Services.Sync.SessionOrderSyncService>(sp =>
            new Services.Sync.SessionOrderSyncService(
                sp.GetRequiredService<LicenseApiClient>(),
                sp.GetRequiredService<SessionRepository>(),
                sp.GetRequiredService<LabelRepository>(),
                sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>(),
                sp.GetRequiredService<Services.Sync.SalesSyncEnvelope>(),
                sp.GetRequiredService<OrderDeck.Core.Sessions.HandoverGate>(),
                sp.GetRequiredService<OrderDeck.Core.Sales.SalesPushApply>(),
                sp.GetRequiredService<IClock>(),
                sp.GetRequiredService<ILogger<Services.Sync.SessionOrderSyncService>>(),
                sp.GetRequiredService<Services.Sync.SyncStatusTracker>()));
        services.AddHostedService<Services.Sync.SessionOrderSyncHostedService>();

        // Yayın ve etiket senkronu (spec 2026-10-13, W1): kopya kimliği (_meta.ReplicaId), yerel
        // satış durumu ve v2 zarfı TEK örnek — hello'nun başarısını zarf tutar, gönderim servisleri
        // aynı örnekten IsReadyForPush okur. Kalp atışını (hello + state, 30 sn, açılışta hemen) W2'den
        // beri satış akışı turu sürer (aşağıda SalesChangesPullHostedService): ayrı state zamanlayıcısı yok.
        services.AddSingleton<ReplicaIdentityRepository>();
        services.AddSingleton<SalesSyncStateRepository>();
        services.AddSingleton<Services.Sync.SalesSyncEnvelope>();
        services.AddSingleton<Services.Sync.SalesSyncStateService>(sp =>
            new Services.Sync.SalesSyncStateService(
                sp.GetRequiredService<LicenseApiClient>(),
                sp.GetRequiredService<Services.Sync.SalesSyncEnvelope>(),
                sp.GetRequiredService<ReplicaIdentityRepository>(),
                sp.GetRequiredService<SalesSyncStateRepository>(),
                sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>(),
                () => sp.GetRequiredService<AppSettings>(),
                sp.GetRequiredService<ILogger<Services.Sync.SalesSyncStateService>>(),
                () =>
                {
                    var (auth, generation) = sp.GetRequiredService<LicenseService>().GetAuthSnapshot();
                    return (auth?.CustomerId, generation);
                }));

        // W1-09 (§8.2): Ws'nin ilk açılışındaki geri doldurma ve birim ayrışması onarımı. Zarf, devir kapısı,
        // gönderim ve hello AYNI örnekler: boşaltma gönderim kapısından geçer, Release kararı kapanış gönderimiyle
        // aynı kilitleri görür, tamamlanma hello'su turla aynı kapıdan. 60 sn'de bir; turda en çok 10 istek.
        // W3-05 (spec 2026-10-13 §3.2, §4.7, §6.4, §8.4-1): bekleyen ödeme kayıtları — gönderilemeyen finish'ler ve mod
        // Off'taki kirasız kayıtlar, iki kipte. Gönderici TEK örnek: geri doldurma turu (60 sn, geri doldurmanın
        // durumundan bağımsız), mod On açılışının 1. adımı (İLK kuyruk), kapanış gönderimi ve ödeme isteğinin ön gönderimi
        // ile akış sonu (yalnız finish) aynı kapıdan geçer — aynı kayıt aynı anda iki kez gitmez. Zarf tekil örnek (geri
        // yüklemeden sonra kip tazelenene kadar istek yok).
        services.AddSingleton<PendingPaymentRecordRepository>();
        services.AddSingleton<Services.Sync.PaymentRecordSender>();
        // W3-06 (§6.4 "Ödeme geçmişi (mod Off'ta da)"): mod Off'ta her teslim ya da belirsiz gönderimden sonra kirasız
        // kayıt — PaymentRequestService'in isteğe bağlı parametresi; kayıt AYNI göndericinin kuyruğuna.
        services.AddSingleton<Services.Sync.PaymentOffRecordWriter>();
        // W3-07 (spec 2026-10-13 §6.4): ödeme isteğinin mod On sarmalı — PaymentRequestService'in isteğe bağlı parametresi
        // (yerel kip Off'ta hiçbir şey yapmaz). Ön gönderim AYNI örneklerden: bekleyen komutlar satış akışı servisinin
        // tek göndericisinden, finish'ler tek ödeme kaydı göndericisinden, müşteri ve oturum/etiket gönderim kapısından.
        services.AddSingleton<Services.Sync.PaymentLeaseCoordinator>();

        services.AddSingleton<SalesBackfillRepository>();
        services.AddSingleton<Services.Sync.SalesBackfillService>(sp =>
            new Services.Sync.SalesBackfillService(
                sp.GetRequiredService<LicenseApiClient>(),
                sp.GetRequiredService<Services.Sync.SalesSyncEnvelope>(),
                sp.GetRequiredService<Services.Sync.SalesSyncStateService>(),
                sp.GetRequiredService<Services.Sync.SessionOrderSyncService>(),
                sp.GetRequiredService<Services.Sync.ShipmentSyncService>(),
                sp.GetRequiredService<Services.Sync.PaymentRecordSender>(),
                sp.GetRequiredService<SalesBackfillRepository>(),
                sp.GetRequiredService<SyncCursorRepository>(),
                sp.GetRequiredService<OrderDeck.Core.Sessions.HandoverGate>(),
                sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>(),
                sp.GetRequiredService<IClock>(),
                sp.GetRequiredService<ILogger<Services.Sync.SalesBackfillService>>()));
        // W3-06 (§6.4 "Ödeme geçmişi", §8.2-6): ödeme geçmişi geri doldurması — yerel işlerden kirasız kayıtlar AYNI
        // göndericinin kuyruğuna, tamamlanma hello'su aynı durum servisinden (turla aynı kapı). Ödeme akışıyla AYNI
        // CustomerBusySet: kişisi akışta olan işi okumaz (uçuştaki gönderim). Sürücüsü geri doldurma turu (aşağıdaki
        // hosted service): ayrı zamanlayıcı yok.
        services.AddSingleton<Services.Sync.PaymentHistoryBackfill>(sp =>
            new Services.Sync.PaymentHistoryBackfill(
                sp.GetRequiredService<LicenseApiClient>(),
                sp.GetRequiredService<Services.Sync.SalesSyncEnvelope>(),
                sp.GetRequiredService<Services.Sync.SalesSyncStateService>(),
                sp.GetRequiredService<SalesSyncStateRepository>(),
                sp.GetRequiredService<PaymentJobRepository>(),
                sp.GetRequiredService<CustomerRepository>(),
                sp.GetRequiredService<LabelRepository>(),
                sp.GetRequiredService<CustomerBusySet>(),
                sp.GetRequiredService<Services.Sync.PaymentRecordSender>(),
                sp.GetRequiredService<PendingPaymentRecordRepository>(),
                sp.GetRequiredService<SyncCursorRepository>(),
                sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>(),
                sp.GetRequiredService<IClock>(),
                sp.GetRequiredService<ILogger<Services.Sync.PaymentHistoryBackfill>>()));
        services.AddHostedService<Services.Sync.SalesBackfillHostedService>();

        // WhatsApp template push (Faz 2, 2026-05-15): SettingsViewModel.Save
        // tetiklediğinde server'a PUT'lar. Periyodik değil, on-demand.
        services.AddSingleton<Services.Sync.WhatsAppTemplateSyncService>();

        // Payment account sync (Faz 0c-2): IBAN + AccountHolder periyodik push.
        // 5 dakika cadence — değer değişmezse no-op (R10-D04: karşılaştırma
        // tabanı kalıcı, PaymentAccountSyncStateRepository).
        services.AddSingleton<Services.Sync.PaymentAccountSyncService>();
        services.AddHostedService<Services.Sync.PaymentAccountSyncHostedService>();

        // WPF customer projection sync (Faz 0c-2): lokal Customer tablosunun
        // LicenseServer'a delta sync'i. 60 sn cadence, 500'lük batch, watermark
        // SyncCursor tablosunda (R6-04). Shopper app login match için gerekli.
        // Bölüm C6: biçim 2 (tam alan + birim damgaları), imleç customer-projection-out-v2,
        // yanıttaki yönlendirmeler yerel satırı asıl kayda taşır (CustomerSyncRepository).
        services.AddSingleton<Services.Sync.WpfCustomerProjectionSyncService>();
        services.AddHostedService<Services.Sync.WpfCustomerProjectionSyncHostedService>();

        // Çoklu bilgisayar müşteri akışı (Bölüm C): diğer bilgisayarların ve Shopper
        // uygulamasının müşteri değişiklikleri, kopya yönlendirmeleri, KVKK silmeleri.
        // Eski ShopperRegistrationIngest'in yerine. 30 sn; açılışta hemen bir tur (Faz 0).
        // İzleyici TEK örnek: durum satırı (D2) ve form oynatması (C10) akışın yazdığını okur.
        services.AddSingleton<Services.Sync.SyncStatusTracker>();
        services.AddSingleton<Services.Sync.CustomerChangesPullService>();
        services.AddHostedService<Services.Sync.CustomerChangesPullHostedService>();

        // Yayın ve etiket senkronu W2 (spec 2026-10-13 §5.4): satış değişiklik akışı. TEK 30 sn'lik sürücü — turun
        // ilk adımı sales/state kalp atışı (her kipte); mod On'da uzak canlı yayın aynası, ön gönderim (müşteri, oturum
        // ve etiket) ve akış. Akış deposu ödeme akışıyla AYNI CustomerBusySet'i alır (U13); sayfalar müşteri akışının
        // tur kilidi altında uygulanır (aynı CustomerChangesPullService örneği). Açılışta hemen bir tur.
        services.AddSingleton<SalesFeedRepository>();
        services.AddSingleton<SalesFeedFailureRepository>();
        services.AddSingleton<RemoteLiveSessionRepository>();
        // W2-10 (spec 2026-10-13 §8.4): kip adımı — satış akışı turu başarılı state'in hemen ardından çağırır. Açılışın
        // 1. adımı giden kuyrukları AYNI gönderim servisleriyle boşaltır (W3-05: önce bekleyen ödeme kayıtları, sonra
        // müşteri, oturum ve etiket gönderim kapısından, kargo, dekont). Tur isteğe bağlı parametreyle alır
        // (CustomerSyncDiTests denetler).
        services.AddSingleton<Services.Sync.ISalesOpeningFlush>(sp => new Services.Sync.SalesOpeningFlush(
            sp.GetRequiredService<Services.Sync.PaymentRecordSender>(),
            sp.GetRequiredService<Services.Sync.WpfCustomerProjectionSyncService>(),
            sp.GetRequiredService<Services.Sync.SessionOrderSyncService>(),
            sp.GetRequiredService<Services.Sync.ShipmentSyncService>(),
            sp.GetRequiredService<Services.Sync.PaymentSyncService>(),
            sp.GetRequiredService<SalesSyncStateRepository>()));
        services.AddSingleton<Services.Sync.SalesModeCoordinator>();
        services.AddSingleton<Services.Sync.SalesChangesPullService>();
        services.AddHostedService<Services.Sync.SalesChangesPullHostedService>();

        // W2-04 (spec 2026-10-13 §4.6, §5.3): satış komutlarının istemcisi. Yanıtları akışla AYNI depoyla (aynı
        // CustomerBusySet) yazar; zarf ve güncelleme sorusu tekil örnekler.
        services.AddSingleton<SalesConflictLogRepository>();
        services.AddSingleton<Services.Sync.SalesCommandClient>();

        // W3-03 (spec 2026-10-13 §4.8, §6.2, Y4): ayar ekranının mod On'daki kargo yazıcısı (PUT shipping-settings).
        // Önbelleği satış durumu deposuna yazar (sağlayıcı oradan okur); mode-off'ta Off turu satış akışı servisinden
        // tembel çözülür. Ayar ekranı isteğe bağlı parametreyle alır (CustomerSyncDiTests denetler).
        services.AddSingleton(sp => new Services.Sync.LicenseShippingSettingsWriter(
            sp.GetRequiredService<LicenseApiClient>(),
            sp.GetRequiredService<Services.Sync.SalesSyncEnvelope>(),
            sp.GetRequiredService<SalesSyncStateRepository>(),
            sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>(),
            () => sp.GetRequiredService<Services.Sync.SalesChangesPullService>().RequestModeOffRound(),
            sp.GetRequiredService<ILogger<Services.Sync.LicenseShippingSettingsWriter>>()));

        // W2-07 (spec 2026-10-13 §5.5): bekleyen satış komutları (kalıntı kuyruğun çevrimdışı iptali ve ilk baskısı).
        // Gönderici TEK örnek: satış akışı turu (akıştan önce), kuyruk baskısının anlık gönderimi ve ödeme ön gönderimi
        // (W3) aynı kapıdan geçer — aynı komut aynı anda iki kez gitmez.
        services.AddSingleton<PendingSalesCommandRepository>();
        services.AddSingleton<Services.Sync.PendingSalesCommandSender>();

        // W2-11 (spec 2026-10-13 §8.5): disable turunun yerel adımları — kip adımı isteğe bağlı parametreyle alır
        // (CustomerSyncDiTests denetler). Kargo ayarının kopyası CANLI AppSettings örneğine ve diske (Update) yazılır;
        // bekleyen komutlar aynı LabelService ile yerel yazıma çevrilir. Yarıda kalan 3. adım açılışta, gönderimlerden
        // önce yeniden koşar (aşağıda, göçten sonra). Satış akışı turu komut istemcisinin mode-off'unu isteğe bağlı
        // parametreyle dinler.
        services.AddSingleton<Services.Sync.SalesModeOffRound>();

        // W2-05 (spec 2026-10-13 §5.3): düzenleme yönlendiricisi — müşteri kartı, Basılanlar (toplu iptal, yeniden
        // bas) ve yedek çekmecesi bunun üzerinden yazar. Mod Off'ta bugünkü LabelService çağrısı (kapı ve ağ yok).
        // Devir kapısı TEK örnek: kapanış gönderimiyle aynı kilitler. Bağlantı ölçüsü son sales/state'ten (satış akışı
        // turunun kalp atışı); yeniden baskının önbellek notu akışın son yetiştiği andan. W2-08: dekontun kargo adımı ve
        // eşik kararı da buradan (mod Off'ta aynı ShipmentService, mod On'da attach-shipment / shipment-decision).
        // Plan 2026-12-18 W05: yayın dışı satışın (add-sale) hazır bilgisi bu lisansın son sales/state'inden.
        services.AddSingleton<Services.Sales.SalesConnectivity>(sp => new Services.Sales.SalesConnectivity(
            () => sp.GetRequiredService<Services.Sync.SalesSyncStateService>().LastState,
            () => sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>().CurrentLicenseKey));
        services.AddSingleton<Services.Sales.ILabelEditor>(sp => new Services.Sales.SalesEditRouter(
            sp.GetRequiredService<LabelService>(),
            sp.GetRequiredService<LabelRepository>(),
            sp.GetRequiredService<SessionRepository>(),
            sp.GetRequiredService<SalesSyncStateRepository>(),
            sp.GetRequiredService<OrderDeck.Core.Sessions.HandoverGate>(),
            sp.GetRequiredService<Services.Sync.SalesCommandClient>(),
            sp.GetRequiredService<Services.Sync.PendingSalesCommandSender>(),
            sp.GetRequiredService<Services.Sales.SalesConnectivity>(),
            sp.GetRequiredService<OrderDeck.Core.Sales.ShipmentService>(),
            sp.GetRequiredService<OrderDeck.Core.Storage.Repositories.ShipmentRepository>(),
            sp.GetRequiredService<CustomerRepository>(),
            () => sp.GetRequiredService<Services.Sync.SalesChangesPullService>().Status.LastCaughtUpAt,
            sp.GetRequiredService<ILogger<Services.Sales.SalesEditRouter>>(),
            sp.GetRequiredService<Services.Sync.IBankStateSource>(),
            sp.GetRequiredService<PendingSalesCommandRepository>(),
            OrderDeck.App.Services.Sales.SalesEditRouter.OffBroadcastReadyFrom(
                () => sp.GetRequiredService<Services.Sync.SalesSyncStateService>().LastState,
                () => sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>().CurrentLicenseKey)));

        // W2-09 (spec 2026-10-13 §5.7, §4.6 force-end): uzak yayın çipleri, "Yayını bitir…" ve kendi yayınının bandı.
        // Ayna, komut istemcisi ve bağlantı ölçüsü tekil örnekler; sessizlik eşiği bu lisansın son sales/state'inden (15
        // sabit yazılmaz); başarılı force-end'den sonraki akış turu aynı servisin turu (tur kilidi paylaşılır). Kabuk
        // isteğe bağlı parametreyle alır (CustomerSyncDiTests denetler).
        services.AddSingleton(sp => new ViewModels.RemoteSessionsViewModel(
            sp.GetRequiredService<RemoteLiveSessionRepository>(),
            sp.GetRequiredService<SalesSyncStateRepository>(),
            sp.GetRequiredService<SessionRepository>(),
            sp.GetRequiredService<Services.Sync.SalesCommandClient>(),
            sp.GetRequiredService<Services.Sales.SalesConnectivity>(),
            () => sp.GetRequiredService<Services.Sync.SalesSyncStateService>().LastState,
            () => sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>().CurrentLicenseKey,
            ct => sp.GetRequiredService<Services.Sync.SalesChangesPullService>().TourOnceAsync(ct),
            sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<ILogger<ViewModels.RemoteSessionsViewModel>>()));

        // Faz 0 (D1): gönderilmemiş kayıt ve dikkat sayacı — durum satırı (D2/D3) ve kapanış
        // uyarısı okur. İlk tüketicileri İSTEĞE BAĞLI kurucu parametresi: kayıt eksikse sessizce
        // null olurdu (CustomerSyncDiTests denetler).
        services.AddSingleton<SyncOutboxRepository>();
        // W2-09 (spec 2026-10-13 §5.7): dikkat sayacına devredilemeyen kendi yayınları da girer (satış akışı turunun
        // ölçüsü, veritabanında değil).
        services.AddSingleton(sp => new Services.Sync.SyncPendingCounter(
            sp.GetRequiredService<SyncOutboxRepository>(),
            sp.GetRequiredService<SyncCursorRepository>(),
            sp.GetRequiredService<Services.Sync.ICurrentLicenseProvider>(),
            () => sp.GetRequiredService<Services.Sync.SalesChangesPullService>().StuckHandovers.Count));

        // Faz 0 (D5): kapanışta "gönder ve kapat" — bekleyen sayıya (D1) giren her gönderim, kuyruğu
        // boşaltana dek, toplam süre sınırıyla (sıra ve paylar SyncFlushService.ForClose'ta).
        // Servisler kurulurken çözülür: eksik kayıt kapanışta değil DI testinde (CustomerSyncDiTests)
        // düşsün.
        services.AddSingleton(sp => OrderDeck.App.Services.Sync.SyncFlushService.ForClose(
            sp.GetRequiredService<Services.Sync.PaymentRecordSender>(),
            sp.GetRequiredService<Services.Sync.WpfCustomerProjectionSyncService>(),
            sp.GetRequiredService<Services.Sync.SessionOrderSyncService>(),
            sp.GetRequiredService<Services.Sync.PaymentSyncService>(),
            sp.GetRequiredService<Services.Sync.ShipmentSyncService>(),
            sp.GetRequiredService<ILogger<Services.Sync.SyncFlushService>>()));

        // Katalog replikası (Stok Faz 1b): sunucudaki katalogun tam anlık
        // görüntüsü yerel SQLite'a yazılır. Ritim İKİ kademeli — ilk GERÇEKTEN
        // başarılı tura kadar 30 saniye, sonra 5 dakika (bkz.
        // CatalogSyncHostedService): açılışta lisans anahtarı henüz
        // çözülmemişken tek ritim 5 dakika olsaydı taze giriş yapan operatör
        // bütün yayın hazırlığı boyunca boş katalogla otururdu. Fotoğraf baytları
        // presigned R2 adresinden KİMLİKSİZ bir istemciyle çekiliyor —
        // LicenseApiClient'ın istemcisi Authorization ekler ve presigned
        // isteği bozardı.
        // Adı tam nitelikli yazıyoruz: ifade bağlamında `Services`,
        // AppHost'un statik IServiceProvider özelliğine bağlanıyor.
        services.AddHttpClient(OrderDeck.App.Services.Sync.CatalogSyncService.PhotoClientName);
        services.AddSingleton<Services.Sync.CatalogSyncService>();
        services.AddHostedService<Services.Sync.CatalogSyncHostedService>();
        services.AddSingleton<Services.Sync.StockSyncService>();
        services.AddHostedService<Services.Sync.StockSyncHostedService>();

        // UI freeze diagnostic (2026-05-13): her 5 dakikada bir UI thread'in
        // responsive olduğunu log'a yazan heartbeat. Donma anında log'da
        // "UI HEARTBEAT: thread unresponsive" mesajı oluşur — bir sonraki
        // analizde donma penceresinin tam zamanı belli olur.
        services.AddSingleton(System.Windows.Threading.Dispatcher.CurrentDispatcher);
        services.AddHostedService<Services.Diagnostics.UiHeartbeatHostedService>();

        // Her Gelen Ödemeler açılışı kendi Elle gir formunu ve banka görünümünü kurar.
        services.AddTransient<ViewModels.DekontEkleViewModel>();
        services.AddTransient(sp =>
        {
            var bankState = sp.GetRequiredService<Services.Sync.IBankStateSource>();
            var licenseApi = sp.GetRequiredService<LicenseApiClient>();
            return new ViewModels.GelenOdemelerViewModel(sp.GetRequiredService<ViewModels.DekontEkleViewModel>(),
                () => bankState.GetBankObservation(), licenseApi, sp.GetRequiredService<IShippingSettingsProvider>(),
                sp.GetRequiredService<Services.Sales.BankShippingDecisionEffects>());
        });
        services.AddSingleton<Func<ViewModels.GelenOdemelerViewModel>>(sp =>
            () => sp.GetRequiredService<ViewModels.GelenOdemelerViewModel>());
        services.AddSingleton<Services.Sync.IBankStateSource, Services.Sync.SalesSyncBankStateSource>();
        services.AddSingleton<Services.Sales.BankShippingDecisionEffects>();

        // Intake form settings (Phase 4f Task 10)
        services.AddTransient<ViewModels.IntakeFormSettingsViewModel>();

        // Müşteri App settings (Faz 0c-2)
        services.AddTransient<ViewModels.ShopperAppSettingsViewModel>();

        // WhatsApp Cloud API şablon seçici + yuva eşlemesi
        services.AddTransient<ViewModels.WhatsAppCloudSettingsViewModel>();

        // Licensing dialogs (Phase 4b)
        services.AddTransient<ViewModels.LoginDialogViewModel>();
        services.AddTransient<ViewModels.AccountDialogViewModel>();

        // First-run setup wizard. VM transient so a re-run (operator skipped
        // the first time) gets fresh state instead of stale step number or
        // cached license status.
        services.AddTransient<ViewModels.FirstRunWizardViewModel>();

        // Faz 4a: tam-ekran açılış durumları. Yığın TEK örnek — hem
        // IAppGateService olarak enjekte ediliyor hem de AppRootView'daki
        // GateHost'un DataContext'i.
        services.AddSingleton<Services.Gates.AppGateStack>();
        services.AddSingleton<Services.Gates.IAppGateService>(
            sp => sp.GetRequiredService<Services.Gates.AppGateStack>());
        services.AddSingleton<Views.AppRootView>();

        services.AddSingleton<Startup.IStartupGates, Startup.WpfStartupGates>();
        // WpfStartupEnvironment iki kayıtla giriyor: App.OnExit
        // StopBackgroundServices() için somut tipe ihtiyaç duyuyor.
        services.AddSingleton<Startup.WpfStartupEnvironment>();
        services.AddSingleton<Startup.IStartupEnvironment>(
            sp => sp.GetRequiredService<Startup.WpfStartupEnvironment>());
        services.AddSingleton<Startup.StartupFlow>();

        Services = services.BuildServiceProvider();

        // Wire LicenseApiClient → TokenRefresher.TryRefreshAsync as the on-401
        // callback. Done post-build because both services participate in a
        // construction cycle (LicenseApiClient ← TokenRefresher ← LicenseApiClient
        // via LicenseService) that DI can't resolve directly.
        var licenseApi = Services.GetRequiredService<LicenseApiClient>();
        var refresher = Services.GetRequiredService<TokenRefresher>();
        var licenseService = Services.GetRequiredService<LicenseService>();
        licenseApi.OnUnauthorized = refresher.TryRefreshAsync;
        licenseApi.OnSessionUnauthorized = refresher.TryRefreshSessionAsync;
        licenseApi.GetBankAuthSnapshot = licenseService.GetAuthSnapshot;
        licenseApi.StartBankRetry = licenseService.TryStartBankRetry;

        // Açılışta ölçülen bütünlük sonucu (bkz. BootDatabaseState). Logger
        // ancak burada var; ölçümün kendisi migration'dan önce yapıldı.
        if (bootDatabaseState.IntegrityError is { } integrityError)
        {
            Services.GetRequiredService<ILogger<AppHost>>().LogError(
                "Yerel veritabanı açılışta quick_check'ten geçemedi: {Error}. " +
                "Sorgular beklenmedik biçimde patlarsa sebebi bu olabilir; bulut yedeğinden geri yükleme önerilir.",
                integrityError);
        }

        // Apply migrations once at boot
        Services.GetRequiredService<MigrationRunner>().Run();
        // Spec 2026-10-13 §8.7: göç 049'dan eski bir yedek geri yüklendiyse 049 az önce yeni bir
        // kopya kimliği tohumladı; RestoreService'in bıraktığı işaret önceki kimliği ekler (ilk
        // sales/hello taşır). İşaret yoksa hiçbir şey yapmaz. Uygulanamazsa işaret sonraki açılışa
        // kalır ve bu süreçte satış senkronu sunucuya hiç istek göndermez: geri yüklenmiş kopya
        // önceki kimliksiz konuşursa sunucu onu özgün sanır, geri doldurmada yereli kazandırır (M20).
        var restoreMarker = RestoreReplicaMarker.ApplyAtBoot(
            AppPaths.DatabaseFile,
            Services.GetRequiredService<ReplicaIdentityRepository>(),
            Services.GetRequiredService<ILogger<AppHost>>());
        // §8.7 (W2-10): geri yüklenmiş süreçte gönderim hello, sales/state ve kip adımından sonra açılır. "Bu süreçte
        // geri yüklendi" şimdi okunur — ilk hello bekleyen önceki kimliği silmeden.
        var salesEnvelope = Services.GetRequiredService<Services.Sync.SalesSyncEnvelope>();
        if (restoreMarker.Unresolved) salesEnvelope.HoldUntilRestart();
        else salesEnvelope.CaptureRestoreAtBoot(markerApplied: restoreMarker.Previous is not null);
        // U15: kalmış SyncApplyGuard satırı (bir hatanın artığı) bütün damgalamayı
        // ve gönderimi sessizce kapatır; kapsamlar satırı commit'ten önce sildiği için görünen her
        // satır artıktır.
        var staleGuards = SyncApplyScope.ClearStale(Services.GetRequiredService<IDbConnectionFactory>());
        if (staleGuards > 0)
            Services.GetRequiredService<ILogger<AppHost>>().LogWarning(
                "SyncApplyGuard'da kalmış {Count} kilit satırı silindi — kaldığı sürece müşteri düzenlemeleri damgalanmadı ve gönderilmedi",
                staleGuards);

        // Spec 2026-10-13 §6.1, §8.2-7: müşteri toplamları artık etiketlerden türetiliyor; eski fark
        // sayaçlarının birikmiş kayması ilk açılışta bir kez, tek işlemde düzeltilir
        // (SalesSyncState.AggregatesDerivedAt). Günlükte yalnız sayılar; hata açılışı durdurmaz.
        CustomerAggregatesBoot.Run(
            Services.GetRequiredService<IDbConnectionFactory>(),
            Services.GetRequiredService<IClock>().UnixNow(),
            Services.GetRequiredService<ILogger<AppHost>>());

        // Spec 2026-10-13 §7.4, §8.2-8: Y5'in yerel yolu dosya tutarını farkla değiştirir; tabanı ilk açılışta
        // bir kez türetilir (Ws öncesi iptal edilmiş bağlı etiket açık dosyada hâlâ duruyordu). ClearStale'den
        // SONRA: kalmış kilit satırı TR_Shipment_Enqueue'yu susturur, değişen dosya gönderilmezdi. Arayüzden önce:
        // ilk iptal ya da geri alma türetilmiş tabandan başlamalı. Günlükte yalnız sayılar; hata açılışı durdurmaz.
        ShipmentAmountsBoot.Run(
            Services.GetRequiredService<IDbConnectionFactory>(),
            Services.GetRequiredService<IClock>().UnixNow(),
            Services.GetRequiredService<ILogger<AppHost>>());

        // Spec 2026-10-13 §8.5 (W2-11): disable turu 2. ile 3. adım arasında kesildiyse (yerel kip 0, bekleyen satış
        // komutu dolu) 3. adım burada, hiçbir gönderimden önce yeniden koşar: bekleyen iptal ve baskı onayı olağan yerel
        // yazıma çevrilir, başka bilgisayarın baskı onayı sayılı uyarıyla düşer (Y11). O ana kadar hello ve state görülen
        // kip 1 bildirir. Sonuç (imha, uyarı) satış akışı servisinde saklanır, kabuk abone olunca şeride gider — kabuk
        // henüz yok. Hata açılışı durdurmaz (her tur yeniden dener).
        try
        {
            Services.GetRequiredService<Services.Sync.SalesChangesPullService>().ResumeModeOffAtStartup();
        }
        catch (Exception ex)
        {
            Services.GetRequiredService<ILogger<AppHost>>().LogWarning(ex,
                "Satış senkronu Off turunun bekleyen komutları açılışta yerel yazıma çevrilemedi; satış akışı turu yeniden dener");
        }

        // If a previous run crashed mid-giveaway, mark phantom rows cancelled so the next
        // session starts clean (otherwise GetActiveBySession would surface stale rows).
        var orphans = Services.GetRequiredService<GiveawayRepository>()
            .CancelAllOrphaned(Services.GetRequiredService<IClock>().UnixNow());
        if (orphans > 0)
            Services.GetRequiredService<ILogger<AppHost>>()
                .LogWarning("Cancelled {Count} orphaned giveaway(s) from prior session", orphans);
    }

    internal static void AddLicensingHttpClients(IServiceCollection services)
    {
        // Handler örnekleri ayrı, erişim belirteci ve 401 kancası için istemci tekil.
        services.AddSingleton<LicenseTokenStore>();
        services.AddTransient<LicenseAuthHandler>();

        AddClient(nameof(LicenseApiClient)).AddStandardResilienceHandler();
        AddClient(LicenseApiClient.BankHttpClientName)
            .UseSocketsHttpHandler((handler, _) => handler.AllowAutoRedirect = false)
            .RemoveAllLoggers(); // URL müşteri kimliğini ve sayfalama imlecini taşıyabilir.

        services.AddSingleton(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            var outbox = sp.GetService<SyncOutboxRepository>();
            return new LicenseApiClient(factory.CreateClient(nameof(LicenseApiClient)),
                sp.GetRequiredService<LicenseTokenStore>(), factory.CreateClient(LicenseApiClient.BankHttpClientName))
            {
                ReadSalesSyncQueueEmpty = license =>
                {
                    try
                    {
                        return outbox?.IsSalesSyncQueueEmpty(
                            license, OrderDeck.App.Services.Sync.WpfCustomerProjectionSyncService.CursorName);
                    }
                    catch (Exception ex)
                    {
                        // Kuyruğu doğrulayamamak lisans doğrulamasını engellememeli.
                        Log.Warning(ex, "Satış kuyruğu okunamadı. Kuyruk durumu bilinmiyor.");
                        return null;
                    }
                },
            };
        });

        IHttpClientBuilder AddClient(string name) => services.AddHttpClient(name, (sp, http) =>
        {
            var options = sp.GetRequiredService<IOptions<LicensingOptions>>().Value;
            http.BaseAddress = new Uri(options.ServerBaseUrl);
            http.Timeout = TimeSpan.FromSeconds(options.RequestTimeoutSeconds);
            // Sunucu Activations.AppVersion'ı "OrderDeck-WPF/<sürüm>" deseninden doldurur.
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"OrderDeck-WPF/{ClientVersion()}");
        }).AddHttpMessageHandler<LicenseAuthHandler>();
    }

    private static LicensingOptions BuildLicensingOptions()
    {
        var opt = new LicensingOptions();

        // ORDERDECK_* takes precedence; LIVEDECK_* kept as backward-compat
        // for the rename (Phase 4b shipped under the LiveDeck name). Drop
        // the legacy fallback after one renewal cycle when no installs
        // could plausibly still have the old env vars set.
        var envBase = ReadEnv("ORDERDECK_LICENSE_BASE_URL", "LIVEDECK_LICENSE_BASE_URL");
        if (!string.IsNullOrWhiteSpace(envBase)) opt.ServerBaseUrl = envBase.Trim();

        var envTrialDays = ReadEnv("ORDERDECK_TRIAL_DURATION_DAYS", "LIVEDECK_TRIAL_DURATION_DAYS");
        if (int.TryParse(envTrialDays, out var d) && d >= 0) opt.TrialDurationDays = d;

        var envTrialPath = ReadEnv("ORDERDECK_TRIAL_PROGRAMDATA_PATH", "LIVEDECK_TRIAL_PROGRAMDATA_PATH");
        if (!string.IsNullOrWhiteSpace(envTrialPath)) opt.TrialProgramDataPath = envTrialPath.Trim();

        var envTrialKey = ReadEnv("ORDERDECK_TRIAL_REGISTRY_SUBKEY", "LIVEDECK_TRIAL_REGISTRY_SUBKEY");
        if (!string.IsNullOrWhiteSpace(envTrialKey)) opt.TrialRegistrySubKey = envTrialKey.Trim();

        return opt;
    }

    private static string? ReadEnv(string preferred, string legacyFallback)
    {
        var v = Environment.GetEnvironmentVariable(preferred);
        return !string.IsNullOrWhiteSpace(v) ? v : Environment.GetEnvironmentVariable(legacyFallback);
    }

    /// <summary>Csproj &lt;Version&gt;'dan gelen sürüm (CI release'te -p:Version
    /// tag'den basar; lokal build "0.1.0"). "+commit" metadata'sı UA'ya girmesin
    /// diye kırpılıyor.</summary>
    private static string ClientVersion()
    {
        var info = typeof(AppHost).Assembly
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?
            .InformationalVersion
            ?? typeof(AppHost).Assembly.GetName().Version?.ToString(3)
            ?? "0.0.0";
        var plus = info.IndexOf('+');
        return plus >= 0 ? info[..plus] : info;
    }

    public void Dispose()
    {
        // Modern ServiceProvider only exposes async disposal when any registered
        // service implements IAsyncDisposable (e.g. ExtensionBridgeServer / Kestrel).
        // Calling sync Dispose() on it throws InvalidOperationException, so prefer
        // DisposeAsync and fall back to sync only when permitted.
        if (Services is IAsyncDisposable asyncDisposable)
        {
            System.Threading.Tasks.Task.Run(async () => await asyncDisposable.DisposeAsync())
                .GetAwaiter().GetResult();
        }
        else if (Services is IDisposable disposable)
        {
            disposable.Dispose();
        }
        Serilog.Log.CloseAndFlush();
    }
}
