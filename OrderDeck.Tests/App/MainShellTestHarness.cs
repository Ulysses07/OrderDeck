using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using OrderDeck.App.Services;
using OrderDeck.App.Services.IntakeForm;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Chat;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Labeling;
using OrderDeck.Licensing;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Services;
using OrderDeck.Licensing.Storage;
using OrderDeck.Licensing.Trial;
using OrderDeck.Tests.Fakes;
using OrderDeck.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace OrderDeck.Tests.App;

/// <summary>
/// Shared scaffolding for <see cref="MainShellViewModel"/> tests. Builds an
/// in-memory SQLite + a started session + a synthetic Active license service
/// + every collaborator the VM constructor needs. Returns the VM along with
/// hooks the test author needs (printer, db, label service for backend
/// assertions).
///
/// Originally lived inside <c>MainShellPrintTests</c> as a private static
/// method; extracted here so backup-flow tests + future suites don't
/// duplicate the wiring.
/// </summary>
internal static class MainShellTestHarness
{
    public sealed class FakeLabelPrinter : ILabelPrinter
    {
        public List<List<Label>> Calls { get; } = new();
        public List<IReadOnlySet<string>?> RecipientPaysCalls { get; } = new();
        public List<List<Label>> GiftCalls { get; } = new();

        /// <summary>Her çağrının "DÜZELTME" işareti kümesi (yeniden baskı).</summary>
        public List<IReadOnlySet<string>?> CorrectionCalls { get; } = new();
        public void Print(IReadOnlyList<Label> labels, IReadOnlySet<string>? recipientPaysLabelIds = null,
            IReadOnlySet<string>? correctionLabelIds = null)
        {
            Calls.Add(labels.ToList());
            RecipientPaysCalls.Add(recipientPaysLabelIds);
            CorrectionCalls.Add(correctionLabelIds);
        }
        public void PrintGiftLabels(IReadOnlyList<Label> labels) => GiftCalls.Add(labels.ToList());
    }

    /// <summary>
    /// <b>Her zaman <c>using</c> ile kullan.</b> VM ctor'u üç DispatcherTimer
    /// başlatıyor; çalışan bir timer <c>Dispatcher._timers</c> içinde güçlü
    /// referansla durduğu için, yıkılmayan her harness kendi VM grafiğini
    /// (SQLite bağlantısı dahil) koşunun sonuna kadar canlı tutar.
    /// </summary>
    public sealed record Harness(
        MainShellViewModel Vm,
        FakeLabelPrinter Printer,
        InMemorySqlite Db,
        LabelService Labels,
        CustomerRepository CustomerRepo,
        StreamSessionService Sessions,
        Mock<IClock> Clock,
        FakeDialogService Dialogs,
        string? LicenseKey) : IDisposable
    {
        /// <summary>Kabuğun dinlediği sohbet veri yolu: buna basılan mesaj kabuğa ulaşır.</summary>
        public IChatBus Bus { get; init; } = null!;
        public StockBalanceProvider Stock { get; init; } = null!;

        public void Dispose()
        {
            Vm.Dispose();
            Db.Dispose();
        }
    }

    /// <param name="printerOverride">Verilirse VM bu yazıcıyı kullanır;
    /// <see cref="Harness.Printer"/> yine de oluşturulur ama devre dışıdır.
    /// Gated/throwing yazıcı isteyen yaşam döngüsü testleri için.</param>
    /// <param name="syncStatus">Senkron durum izleyicisi (D3/D4); null = durum satırı kapalı.</param>
    /// <param name="pendingCounter">Bekleyen kayıt sayacı (D3); null = durum satırı kapalı.</param>
    /// <param name="licensed">false = deneme sürümü: lisans kaydı yok, deneme etkin
    /// (<see cref="Harness.LicenseKey"/> null) — StartupFlow'un lisanssız kabul ettiği hâl.</param>
    /// <param name="log">VM'in günlüğü (durum satırı hata uyarısı); null = yazılmaz.</param>
    /// <param name="customerPull">Müşteri akışı (D5b destek eylemi); null = eylem kapalı.</param>
    /// <param name="paymentFollowUp">Fiyat düzeltmesinin ödeme tarafı (düzeltilmiş istek gönderimi), harness'in
    /// veritabanı ve depolarıyla kurulur; null = yok.</param>
    /// <param name="orderSync">Etiket gönderim servisi (W1-08: gönderim sonucunun uyarı şeridi), harness'in
    /// veritabanıyla kurulur; null = yok.</param>
    /// <param name="labelEditor">Düzenleme yönlendiricisi (W2-05), harness'in veritabanı ve etiket servisiyle
    /// kurulur; null = kabuk yalnız yerel düzenleyiciyi kullanır (bugünkü yol).</param>
    /// <param name="remoteSessions">Uzak yayın çipleri ve band (W2-09), harness'in veritabanıyla kurulur; null =
    /// yok.</param>
    /// <param name="instagramHealth">Instagram hesaplarının sağlık izleyicisi (sohbet şeridi, üst nokta, kenar
    /// çubuğu); null = yok, üç yüzey bugünkü gibi.</param>
    /// <param name="viewers">İzleyici sayacı (kenar çubuğunun bağlantı satırları); null = yok.</param>
    /// <param name="chatSources">YouTube, Facebook ve TikTok'un durum izleyicisi (sohbet şeridi, üst nokta, kenar
    /// çubuğu); null = yok, platform satırı çıkmaz.</param>
    /// <param name="chatReconnect">"Sohbeti yenile" sinyali; null = yenileme komutu çalıştırılamaz.</param>
    /// <param name="catalogSync">Kartla aynı replika ve fotoğraf önbelleğini kullanan katalog servisi.</param>
    public static Harness Build(
        OrderDeck.App.Services.Drawers.IDrawerService? drawers = null,
        ILabelPrinter? printerOverride = null,
        OrderDeck.App.Services.Sync.SyncStatusTracker? syncStatus = null,
        OrderDeck.App.Services.Sync.SyncPendingCounter? pendingCounter = null,
        bool licensed = true,
        Microsoft.Extensions.Logging.ILogger<MainShellViewModel>? log = null,
        OrderDeck.App.Services.Sync.CustomerChangesPullService? customerPull = null,
        OrderDeck.App.Services.PriceCorrection.PrintedLabelsNavigator? printedNavigator = null,
        OrderDeck.App.Services.Pages.IPageService? pages = null,
        Func<InMemorySqlite, CustomerRepository, LabelRepository,
            OrderDeck.App.Services.PriceCorrection.CorrectedPaymentRequests>? paymentFollowUp = null,
        Func<InMemorySqlite, OrderDeck.App.Services.Sync.SessionOrderSyncService>? orderSync = null,
        Func<InMemorySqlite, OrderDeck.App.Services.Sync.SalesChangesPullService>? salesPull = null,
        Func<InMemorySqlite, LabelService, StockBalanceProvider, OrderDeck.App.Services.Sales.ILabelEditor>? labelEditor = null,
        Func<InMemorySqlite, RemoteSessionsViewModel>? remoteSessions = null,
        OrderDeck.Chat.Ingestors.Instagram.InstagramHealthMonitor? instagramHealth = null,
        OrderDeck.Core.Chat.ViewerCountTracker? viewers = null,
        OrderDeck.Core.Chat.ChatSourceMonitor? chatSources = null,
        OrderDeck.Core.Chat.ChatReconnectSignal? chatReconnect = null,
        IBankStateSource? bankStateSource = null,
        Func<DekontEkleViewModel, GelenOdemelerViewModel>? gelenOdemelerFactory = null,
        Func<CatalogReplicaRepository, CatalogPhotoCache, CatalogSyncService>? catalogSync = null,
        string? databasePath = null, Action? beforeLabelConnection = null)
    {
        var db = new InMemorySqlite(databasePath);
        new MigrationRunner(db).Run();

        var clock = new Mock<IClock>();
        clock.Setup(c => c.UnixNow()).Returns(1000L);

        var sessionRepo  = new SessionRepository(db);
        var customerRepo = new CustomerRepository(db);
        var labelRepo    = new LabelRepository(db);
        var giveawayRepo = new GiveawayRepository(db);

        var customerSvc  = new CustomerService(customerRepo, sessionRepo, labelRepo, clock.Object);
        var sessionSvc   = new StreamSessionService(sessionRepo, clock.Object);
        IDbConnectionFactory labelDb = db;
        if (beforeLabelConnection is not null)
        {
            var factory = new Mock<IDbConnectionFactory>();
            factory.Setup(f => f.Open()).Callback(beforeLabelConnection).Returns(db.Open);
            labelDb = factory.Object;
        }
        var stockProvider = new StockBalanceProvider(new StockBalanceRepository(db), labelRepo);
        var labelSvc     = new LabelService(labelRepo, customerSvc, labelDb, clock.Object, stock: stockProvider);
        var drawer       = new GiveawayDrawer();
        var giveawaySvc  = new GiveawayService(giveawayRepo, customerSvc, drawer, clock.Object);

        var bus = new ChatBus(ringBufferSize: 50);
        var printer = new FakeLabelPrinter();
        var banner = new GiveawayBannerViewModel(giveawayRepo, clock.Object);
        // Üretilmiş anahtar: testte sabit kimlik bilgisi yazılmaz (CLAUDE.md).
        var licenseKey = licensed ? $"lisans-{Guid.NewGuid():N}" : null;
        var licenseSvc = BuildLicenseService(licenseKey);

        var stubHttp = new HttpClient(new FakeHttpMessageHandler(
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)))
        { BaseAddress = new Uri("http://localhost/") };
        var stubApi = new LicenseApiClient(stubHttp, new LicenseTokenStore());
        var tempStore = new SettingsStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
        // R9-D02: intake imleci artık SyncCursor tablosunda; lisans anahtarı
        // yok (NullLicenseProvider) → servis sync'i sessizce atlar.
        var intakeSync = new IntakeFormSyncService(
            stubApi, customerRepo, new SyncCursorRepository(db),
            new PaymentRequestServiceTestHelpers.NullLicenseProvider(), clock.Object,
            NullLogger<IntakeFormSyncService>.Instance);

        if (sessionSvc.GetActive() is null) sessionSvc.Start("Test", new[] { "instagram" });

        var catalogRepo = new CatalogReplicaRepository(db);
        var photos = new CatalogPhotoCache(Path.Combine(Path.GetTempPath(), "od-test-" + Guid.NewGuid().ToString("N")));
        var resolver = new BroadcastCodeResolver(catalogRepo);
        var productCard = new ProductCardViewModel(resolver, photos, stockProvider);

        // Sahte diyalog servisi ŞART: gerçek WpfDialogService modal bir
        // MessageBox açar, koşuyu kilitler ve kendi mesaj döngüsünde alakasız
        // dispatcher işlerini pompalayarak rastgele hatalar üretir.
        // Confirm varsayılanı false — test yıkıcı bir dala kazara girmesin.
        var dialogs = new FakeDialogService();

        // Düzenleyici akış servisinden ÖNCE kurulur: W2-07 testleri ikisini aynı yatakla (aynı gönderici) kurar.
        var editor = labelEditor?.Invoke(db, labelSvc, stockProvider);

        GelenOdemelerViewModel CreateGelenOdemeler()
        {
            var shipping = new ShippingSettingsProvider(new SalesSyncStateRepository(db), new AppSettings());
            var manual = new DekontEkleViewModel(
                customerRepo, sessionRepo, new PaymentMatcherService(labelRepo, shipping),
                new ShipmentService(new ShipmentRepository(db), labelRepo, new CustomerRepository(db), shipping, clock.Object.UnixNow),
                shipping, NullLogger<DekontEkleViewModel>.Instance, drawers: drawers);
            return gelenOdemelerFactory?.Invoke(manual) ?? new GelenOdemelerViewModel(manual);
        }

        var vm = new MainShellViewModel(
            bus, labelSvc, sessionSvc, printerOverride ?? printer, customerSvc, customerRepo,
            labelRepo, clock.Object, productCard,
            giveawaySvc, banner, licenseSvc, intakeSync, tempStore, dialogs,
            drawers: drawers, pages: pages, syncStatus: syncStatus, pendingCounter: pendingCounter, log: log,
            customerPull: customerPull, printedNavigator: printedNavigator,
            paymentFollowUp: paymentFollowUp?.Invoke(db, customerRepo, labelRepo),
            orderSync: orderSync?.Invoke(db), salesPull: salesPull?.Invoke(db),
            labelEditor: editor, remoteSessions: remoteSessions?.Invoke(db),
            viewers: viewers, instagramHealth: instagramHealth,
            chatSources: chatSources, chatReconnect: chatReconnect,
            gelenOdemelerFactory: drawers is null ? null : CreateGelenOdemeler,
            bankStateSource: bankStateSource, catalogSync: catalogSync?.Invoke(catalogRepo, photos),
            codeResolver: resolver);

        return new Harness(vm, printer, db, labelSvc, customerRepo, sessionSvc, clock, dialogs, licenseKey) { Bus = bus, Stock = stockProvider };
    }

    public static ChatMessageViewModel ChatVm(string username, string text,
        string platform = "instagram", bool blacklisted = false)
    {
        var msg = new ChatMessage(
            Guid.NewGuid().ToString("N"), platform, null,
            username, username, null, text, 1000, Array.Empty<string>());
        return new ChatMessageViewModel(msg, isSenderBlacklisted: blacklisted);
    }

    public static void EnqueueLabel(MainShellViewModel vm, string username, decimal price,
        string text = "alıyorum")
    {
        vm.ActivePriceText = price.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        // AddChatToQueueAsync'i senkron köprülemek burada GÜVENLİ: bu yardımcı
        // çekmece servisi VERİLMEMİŞ harness'te kullanılıyor, o yolda hiç await
        // edilen bir şey yok — metot baştan sona senkron koşup biter.
        vm.AddChatToQueueAsync(ChatVm(username, $"{text} {Guid.NewGuid():N}"))
          .GetAwaiter().GetResult();
    }

    /// <summary>Pre-seeded LicenseService → Active status. Same logic as the original
    /// <c>MainShellPrintTests.BuildActiveLicenseService</c>, lifted unchanged — anahtar artık
    /// üretilmiş. <paramref name="licenseKey"/> null ise hiçbir kayıt yazılmaz: servis deneme
    /// yoluna düşer (TrialActive, <c>CurrentLicense</c> null).</summary>
    private static LicenseService BuildLicenseService(string? licenseKey)
    {
        var dir = Path.Combine(Path.GetTempPath(), "OrderDeckTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        var enc = new EncryptedStore();
        var authStore = new AuthStore(enc, Path.Combine(dir, "auth.dat"));
        var licenseStore = new LicenseStateStore(enc, Path.Combine(dir, "license.dat"));

        if (licenseKey is not null)
        {
            authStore.Save(new AuthRecord(
                CustomerId: Guid.NewGuid(),
                Email: "test@example.test",
                Name: "Test User",
                Token: $"tok-{Guid.NewGuid():N}",
                TokenExpiresAt: DateTimeOffset.UtcNow.AddDays(30)));

            licenseStore.Save(new LicenseRecord(
                LicenseKey: licenseKey,
                SkuCode: "STD",
                ExpiresAt: DateTimeOffset.UtcNow.AddDays(365),
                RemainingDaysAtLastCheck: 365,
                LastValidatedAt: DateTimeOffset.UtcNow,
                LastSuccessfulOnlineAt: DateTimeOffset.UtcNow,
                LastKnownStatus: "Active"));
        }

        const string activeJson = """{"status":"Active","sku":"STD","expiresAt":null,"remainingDays":365}""";
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(activeJson, Encoding.UTF8, "application/json")
        });

        var http = new HttpClient(handler) { BaseAddress = new Uri("https://test.local") };
        var api = new LicenseApiClient(http, new LicenseTokenStore());
        var opts = Options.Create(new LicensingOptions { OfflineGraceDays = 14, TrialDurationDays = 14 });
        var hwId = new StubHardwareIdProvider();
        var trialStorage = new NullTrialStorage();
        var trial = new TrialService(trialStorage, hwId, opts,
            () => DateTimeOffset.UtcNow, NullLogger<TrialService>.Instance);

        var svc = new LicenseService(api, authStore, licenseStore, hwId, opts, trial,
            NullLogger<LicenseService>.Instance);

        svc.InitializeAsync().GetAwaiter().GetResult();
        return svc;
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
            => _responder = responder;
        protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, System.Threading.CancellationToken ct)
            => System.Threading.Tasks.Task.FromResult(_responder(request));
    }

    private sealed class StubHardwareIdProvider : IHardwareIdProvider
    {
        public string GetHardwareId() => "test-hw-id";
        public string? GetLegacyHardwareId() => null;
    }

    private sealed class NullTrialStorage : ITrialStorage
    {
        public string Name => "null";
        public TrialRecord? TryRead() => null;
        public void Write(TrialRecord r) { }
        public void Clear() { }
    }
}
