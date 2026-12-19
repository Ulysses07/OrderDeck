using System.Runtime.ExceptionServices;
using System.Windows.Threading;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sync;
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
using OrderDeck.Tests.Sync;
using OrderDeck.Tests.TestHelpers;
using static OrderDeck.Tests.Sync.SalesEditTestBed;

namespace OrderDeck.Tests.App;

/// <summary>
/// Satış akışı kabukta (spec 2026-10-13 §5.4-6, §5.7 "Akış"; W2-03): arka plandaki akış turu
/// <see cref="SalesChangesPullService.SalesChanged"/> yayar; <c>MainShellViewModel</c> dispatcher üzerinden kuyruktaki
/// kopyayı, Basılanlar'ı ve sayaçları tazeler, satış akışı satırını yalnız mod On'da gösterir. Uçtan uca:
/// <see cref="FakeSalesServer"/> → servis → VM.
/// </summary>
public sealed class MainShellSalesFeedTests : IDisposable
{
    private sealed class License(string key) : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey { get; set; } = key;
    }

    private sealed class Hardware(string id) : IHardwareIdProvider
    {
        public string GetHardwareId() => id;
        public string? GetLegacyHardwareId() => null;
    }

    private readonly FakeSalesServer _server = new();
    private SalesChangesPullService? _pull;
    private SalesSyncEnvelope? _envelope;

    public void Dispose() => _server.Dispose();

    private MainShellTestHarness.Harness Build() => MainShellTestHarness.Build(salesPull: db =>
    {
        var license = new License(_server.Lisans);
        var identity = new ReplicaIdentityRepository(db);
        var stateRepo = new SalesSyncStateRepository(db);
        _envelope = new SalesSyncEnvelope(identity, stateRepo, new Hardware(Guid.NewGuid().ToString("N")), license,
            NullLogger<SalesSyncEnvelope>.Instance);
        var api = new LicenseApiClient(
            new HttpClient(_server, disposeHandler: false) { BaseAddress = new Uri("https://test.local") },
            new LicenseTokenStore());
        var clock = new SystemClock();
        var busy = new CustomerBusySet();
        var cursors = new SyncCursorRepository(db);
        var customerSync = new CustomerSyncRepository(db, busy);
        var customerPush = new WpfCustomerProjectionSyncService(api, customerSync, cursors, license, clock,
            NullLogger<WpfCustomerProjectionSyncService>.Instance);
        _pull = new SalesChangesPullService(api,
            new SalesSyncStateService(api, _envelope, identity, stateRepo, license, () => new AppSettings(),
                NullLogger<SalesSyncStateService>.Instance),
            stateRepo, _envelope, new SalesFeedRepository(db, busy), new SalesFeedFailureRepository(db),
            new RemoteLiveSessionRepository(db), cursors, new LabelRepository(db), customerPush,
            new SessionOrderSyncService(api, new SessionRepository(db), new LabelRepository(db), license, _envelope,
                new HandoverGate(), new SalesPushApply(db), clock, NullLogger<SessionOrderSyncService>.Instance),
            new CustomerChangesPullService(api, new CustomerRepository(db), customerSync, cursors, customerPush, license,
                clock, new SyncStatusTracker(), NullLogger<CustomerChangesPullService>.Instance),
            license, clock, NullLogger<SalesChangesPullService>.Instance);
        return _pull;
    });

    /// <summary>Gövdeyi KENDİ Dispatcher döngüsü olan STA iş parçacığında koşturur (bkz.
    /// <c>MainShellSalesPushWarningTests.RunOnOwnDispatcher</c>): olay arka plandan dispatcher'a taşınır.</summary>
    private static void RunOnOwnDispatcher(Func<Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await body(); }
                catch (Exception ex) { failure = ex; }
                finally { dispatcher.InvokeShutdown(); }
            }));
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue("STA dispatcher koşusu zaman aşımına uğramamalı");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void Exec(IDbConnectionFactory db, string sql, object? param = null)
    {
        using var c = db.Open();
        c.Execute(sql, param);
    }

    [Fact]
    public void Akistan_inen_degisiklik_kuyruk_kopyasini_ve_satis_satirini_dispatcher_uzerinden_tazeler()
        => RunOnOwnDispatcher(async () =>
    {
        using var h = Build();
        // Bu bilgisayarın canlı yayını başka bilgisayardan bitirildi (force-end) ve orada kuyruktaki etiketin kod
        // fiyatı düzeltildi: akış etiketi yeni fiyatla indirir, yayın yerel kalır (M18).
        MainShellTestHarness.EnqueueLabel(h.Vm, "ornek_alici", 100m);
        var queued = h.Vm.PrintQueue.Single();
        var labels = new LabelRepository(h.Db);
        labels.MarkSynced(queued.Id, 1000, labels.GetById(queued.Id)!.Revision, Guid.NewGuid());
        var session = new SessionRepository(h.Db).GetActive()!;
        var sessionId = Guid.ParseExact(session.Id, "N");
        _server.SeedSession(sessionId, DateTimeOffset.FromUnixTimeSeconds(session.StartedAt), null,
            owner: _envelope!.ReplicaId);
        _server.ForceEnd(sessionId);
        var l = labels.GetById(queued.Id)!;
        _server.SeedOrder(new FakeSalesServer.OrderBody(Guid.ParseExact(l.Id, "N"), sessionId, l.CustomerId, l.Platform,
            l.Username, l.DisplayName, l.MessageText, l.Code, 150m, DateTimeOffset.FromUnixTimeSeconds(l.AddedAt), null,
            null, null, false, false, false, null, null, null, null, null, null,
            DateTimeOffset.FromUnixTimeSeconds(1500), null, null), version: 2);
        Exec(h.Db, "UPDATE SalesSyncState SET Mode = 1 WHERE Id = 1");
        h.Vm.SalesSyncStatusText.Should().BeEmpty("ön koşul: tur koşmadan satır yok");

        (await Task.Run(() => _pull!.TourOnceAsync(CancellationToken.None))).Should().Be(SalesPullOutcome.CaughtUp);
        await Dispatcher.Yield(DispatcherPriority.Background);

        h.Vm.PrintQueue.Single().Price.Should().Be(150m, "kuyruktaki kopya akıştan inen değerle tazelendi");
        h.Vm.PrintQueue.Single().Should().BeSameAs(queued, "kopya yerinde değişir (seçim ve sıra korunur)");
        new SessionRepository(h.Db).GetActive()!.Id.Should().Be(session.Id, "canlı yayın kesilmez");
        h.Vm.SalesSyncStatusText.Should().StartWith("Satış: güncel ✓");
        h.Vm.IsSalesSyncHealthy.Should().BeTrue();
        h.Dialogs.Shown.Should().BeEmpty("açılır pencere yok");
        _server.Faults.Should().BeEmpty();
    });

    [Fact]
    public void Kendi_yayini_devri_beklerken_satis_satiri_onde_devrediliyor_der()
        => RunOnOwnDispatcher(async () =>
    {
        // W2-09 (spec 2026-10-13 §5.7 "Kendi yayını devrediliyor"): bitmiş yayının gönderilmemiş etiketi varken
        // kapanış bekletilir (M2); satır bunu söyler, devir görülünce kalkar.
        using var h = Build();
        Exec(h.Db, "UPDATE SalesSyncState SET Mode = 1 WHERE Id = 1");
        (await Task.Run(() => _pull!.TourOnceAsync(CancellationToken.None))).Should().Be(SalesPullOutcome.CaughtUp);
        var session = new SessionRepository(h.Db).GetActive()!;
        MainShellTestHarness.EnqueueLabel(h.Vm, "ornek_alici", 100m);   // gönderilmemiş etiket
        h.Sessions.End(session.Id);

        h.Vm.ApplySalesChanged(new SalesChangedEventArgs([], [], []));

        h.Vm.SalesSyncStatusText.Should().StartWith("Yayın sunucuya devrediliyor… · Satış: ");
        h.Vm.IsSalesSyncHealthy.Should().BeTrue("geçici durum");

        Exec(h.Db, "UPDATE StreamSession SET ReleasedAt = 2000, SyncedAt = 2000 WHERE Id = @id", new { id = session.Id });
        h.Vm.ApplySalesChanged(new SalesChangedEventArgs([], [], []));

        h.Vm.SalesSyncStatusText.Should().StartWith("Satış: ", "devir görüldü");
    });

    [Fact]
    public void Mod_Offta_satis_satiri_gorunmez()
        => RunOnOwnDispatcher(async () =>
    {
        using var h = Build();

        (await Task.Run(() => _pull!.TourOnceAsync(CancellationToken.None))).Should().Be(SalesPullOutcome.ModeOff);
        h.Vm.ApplySalesChanged(new SalesChangedEventArgs([], [], []));

        h.Vm.SalesSyncStatusText.Should().BeEmpty("mod Off'ta (bugün her lisans) satış akışı satırı yok");
        _server.ChangesCalls.Should().BeEmpty();
    });

    // ── Basılmamış yayın dışı etiketler (plan 2026-12-18 W04) ─────────────────────────────────────────────
    //
    // Sunucunun günlük yayın dışı oturumuna (sahipsiz, açılışta devredilmiş, akışta offBroadcastDay) yazılan satışlar
    // akışla iner. Sağ paneldeki "Yayın dışı (N)" sayacı açılışta ve her akış uygulamasından sonra tazelenir; liste
    // seçilenleri kimlikle tekilleştirerek kuyruğa alır; basım kuyruğun bugünkü yolundan (mark-printed) geçer.

    private static readonly DateOnly Gun17 = new(2026, 12, 17);
    private static readonly DateOnly Gun18 = new(2026, 12, 18);

    /// <summary>Çekmeceyi açık tutan sahte yığın: listenin hâli akıştan ve kuyruğa eklemeden sonra okunabilsin.</summary>
    private sealed class HeldDrawers : IDrawerService
    {
        private TaskCompletionSource<bool>? _top;

        public List<string> Titles { get; } = new();

        public Task<bool> ShowAsync(string title, Func<Drawer, object> buildContent)
        {
            Titles.Add(title);
            _top = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _top.Task;
        }

        public bool CloseTop() => _top?.TrySetResult(false) == true;
    }

    /// <summary>Kâğıt çıkarken bir şey yaptırılabilen yazıcı (başka bilgisayar aynı satırı o arada basar).</summary>
    private sealed class HookPrinter : ILabelPrinter
    {
        public List<List<string>> Calls { get; } = new();
        public Action<IReadOnlyList<Label>>? OnPrint { get; set; }

        public void Print(IReadOnlyList<Label> labels, IReadOnlySet<string>? recipientPaysLabelIds = null,
            IReadOnlySet<string>? correctionLabelIds = null)
        {
            lock (Calls) Calls.Add(labels.Select(l => l.Id).ToList());
            OnPrint?.Invoke(labels);
        }

        public void PrintGiftLabels(IReadOnlyList<Label> labels) { }
    }

    private sealed class OffShell : IDisposable
    {
        public required MainShellTestHarness.Harness H { get; init; }
        public required SalesEditTestBed Bed { get; init; }
        public required SalesChangesPullService Pull { get; init; }
        public required HeldDrawers Drawers { get; init; }
        public required HookPrinter Printer { get; init; }

        public OrderDeck.App.ViewModels.MainShellViewModel Vm => H.Vm;

        public void Dispose()
        {
            H.Dispose();
            Bed.Dispose();
        }
    }

    /// <summary>Mod On kabuk: gerçek yönlendirici ve akış turu (<see cref="SalesEditTestBed"/>). <paramref name="beforeOpen"/>
    /// kabuk kurulmadan önce sunucuyu doldurur; akış yerele iner ve kabuğun açılışı o veritabanını görür.</summary>
    private static OffShell BuildOffBroadcast(Action<SalesEditTestBed>? beforeOpen = null)
    {
        var drawers = new HeldDrawers();
        var printer = new HookPrinter();
        SalesEditTestBed? bed = null;
        SalesChangesPullService? pull = null;
        var h = MainShellTestHarness.Build(drawers, printerOverride: printer,
            labelEditor: (db, labels, stock) =>
            {
                bed = new SalesEditTestBed(db, labels, stock);
                bed.ModeOn();
                if (beforeOpen is not null)
                {
                    beforeOpen(bed);
                    // Dispatcher'ı tutmadan: akış iş parçacığı havuzunda iner (kabuk henüz yok).
                    Task.Run(bed.PullAsync).GetAwaiter().GetResult();
                }
                return bed.Router;
            },
            salesPull: _ => pull = bed!.CreatePull());
        return new OffShell { H = h, Bed = bed!, Pull = pull!, Drawers = drawers, Printer = printer };
    }

    /// <summary>Gerçek akış turu (arka planda) ve dispatcher'daki uygulaması.</summary>
    private static async Task TourAsync(OffShell s)
    {
        (await Task.Run(() => s.Pull.TourOnceAsync(CancellationToken.None))).Should().Be(SalesPullOutcome.CaughtUp);
        await Dispatcher.Yield(DispatcherPriority.Background);
    }

    [Fact]
    public void YayinDisi_SayacAkislaGuncellenir()
        => RunOnOwnDispatcher(async () =>
    {
        var customer = Guid.Empty;
        using var s = BuildOffBroadcast(bed =>
        {
            customer = bed.RemoteCustomer();
            var day = bed.Server.SeedOffBroadcastSession(Gun17);
            bed.RemoteOrder(day, customer, 120m, printed: false);
            bed.RemoteOrder(day, customer, 130m, printed: false);
            bed.RemoteOrder(day, customer, 140m, printed: true);
            // Başka bilgisayarın devredilmiş yayınının basılmamış satırı yayın dışı değildir.
            bed.RemoteOrder(bed.RemoteSession(), customer, 150m, printed: false);
        });

        s.Vm.OffBroadcastUnprintedCount.Should().Be(2, "açılışta önceki eşitlemenin indirdiği basılmamış satırlar");
        s.Vm.HasOffBroadcastUnprinted.Should().BeTrue();
        s.Vm.OpenOffBroadcastLabelsCommand.CanExecute(null).Should().BeFalse(
            "canlı yayın sürerken pencere açılmaz, yalnız sayaç görünür");

        // Panelden ertesi günün satışı: akış uygulamasından sonra sayaç tazelenir.
        var gun18 = s.Bed.Server.SeedOffBroadcastSession(Gun18);
        s.Bed.RemoteOrder(gun18, customer, 160m, printed: false);
        await TourAsync(s);

        s.Vm.OffBroadcastUnprintedCount.Should().Be(3, "akıştan inen satış sayılır");
        s.Drawers.Titles.Should().BeEmpty("liste kendiliğinden açılmaz");
        s.H.Dialogs.Shown.Should().BeEmpty("açılır pencere yok");

        // Yayın bitince düğme listeyi açar; yazma yetkisi yokken pasif.
        s.H.Dialogs.ConfirmResult = _ => true;
        await s.Vm.EndStreamCommand.ExecuteAsync(null);
        s.Vm.OpenOffBroadcastLabelsCommand.CanExecute(null).Should().BeTrue();
        s.Vm.IsLicenseWritable = false;
        s.Vm.OpenOffBroadcastLabelsCommand.CanExecute(null).Should().BeFalse("yazma yetkisi yokken düğme pasif");
    });

    [Fact]
    public void Kuyruga_IkiKezEklenmez()
    {
        Guid a = default, b = default, day = default, broadcast = default;
        using var s = BuildOffBroadcast(bed =>
        {
            var customer = bed.RemoteCustomer();
            day = bed.Server.SeedOffBroadcastSession(Gun17);
            a = bed.RemoteOrder(day, customer, 120m, printed: false);
            b = bed.RemoteOrder(day, customer, 130m, printed: false);
            broadcast = bed.RemoteOrder(bed.RemoteSession(), customer, 150m, printed: false);
        });
        var liveSession = s.H.Sessions.GetActive()!.Id;
        MainShellTestHarness.EnqueueLabel(s.Vm, "canli_alici", 100m);
        var live = s.Vm.PrintQueue.Single();

        s.Vm.EnqueueOffBroadcastLabels([N(a), N(a)]).Should().Be(1, "aynı satır iki kez seçilse de bir kez eklenir");
        s.Vm.EnqueueOffBroadcastLabels([N(a), N(b)]).Should().Be(1, "kuyruktaki satır yeniden eklenmez");
        s.Vm.EnqueueOffBroadcastLabels([N(b), live.Id, N(broadcast)]).Should().Be(0,
            "kuyruktaki satır, canlı yayının satırı ve yayın oturumunun satırı yayın dışı listesinden eklenmez");

        s.Vm.PrintQueue.Select(r => r.Id).Should().Equal(live.Id, N(a), N(b));
        s.Vm.PrintQueue[0].Should().BeSameAs(live, "yerel yayının kuyruk satırı yerinde kalır");
        s.Bed.Labels.GetQueue(liveSession).Select(l => l.Id).Should().Equal([live.Id], "canlı yayının kuyruğu değişmez");
        s.Bed.LabelRepo.GetById(N(a))!.SessionId.Should().Be(N(day), "satış günün oturumunda kalır");
        s.Vm.OffBroadcastUnprintedCount.Should().Be(2, "kuyruğa almak basmak değildir");
        s.Bed.Server.CommandCalls.Should().BeEmpty("kuyruğa ekleme sunucuya gitmez");
    }

    [Fact]
    public void BaskaPcBasti_ListedenDuser()
        => RunOnOwnDispatcher(async () =>
    {
        Guid a = default, b = default, c = default;
        using var s = BuildOffBroadcast(bed =>
        {
            var customer = bed.RemoteCustomer();
            var day = bed.Server.SeedOffBroadcastSession(Gun17);
            a = bed.RemoteOrder(day, customer, 120m, printed: false);
            b = bed.RemoteOrder(day, customer, 130m, printed: false);
            c = bed.RemoteOrder(day, customer, 140m, printed: false);
        });
        s.H.Dialogs.ConfirmResult = _ => true;
        await s.Vm.EndStreamCommand.ExecuteAsync(null);              // liste yayın dışında açılır

        var opened = s.Vm.OpenOffBroadcastLabelsCommand.ExecuteAsync(null);
        var list = s.Vm.OffBroadcastLabels;
        list.Should().NotBeNull();
        s.Drawers.Titles.Should().Equal("Basılmamış yayın dışı etiketler");
        list!.Rows.Select(r => r.Id).Should().BeEquivalentTo([N(a), N(b), N(c)]);
        foreach (var row in list.Rows) row.IsSelected = row.Id != N(c);
        list.SelectedIds.Should().BeEquivalentTo([N(a), N(b)]);
        list.AddToQueue().Should().Be(2);
        s.Vm.PrintQueue.Select(r => r.Id).Should().BeEquivalentTo([N(a), N(b)]);

        // Başka bilgisayar a'yı bastı: akış inince satır listeden ve kuyruktan düşer.
        s.Bed.Server.MutateOrder(a, o => o with { PrintedAt = T0.AddHours(2) });
        await TourAsync(s);

        list.Rows.Select(r => r.Id).Should().BeEquivalentTo([N(b), N(c)]);
        s.Vm.PrintQueue.Select(r => r.Id).Should().Equal(N(b));
        s.Vm.OffBroadcastUnprintedCount.Should().Be(2);

        // b'yi bu bilgisayar basarken başka bilgisayar da bastı: kâğıt çıkar, bugünkü mark-printed yolu imha uyarısı verir.
        s.Printer.OnPrint = labels =>
        {
            if (labels.Any(l => l.Id == N(b))) s.Bed.Server.MutateOrder(b, o => o with { PrintedAt = T0.AddHours(3) });
        };
        await s.Vm.PrintCommand.ExecuteAsync(null);

        s.Printer.Calls.Should().ContainSingle().Which.Should().Equal(N(b));
        var marks = s.Bed.Server.CommandCalls.Select(call => call.Command).ToList();
        marks.Should().OnlyContain(cmd => cmd.Kind == "mark-printed");
        marks.Select(cmd => cmd.CommandId).Distinct().Should().ContainSingle(
            "tek kâğıt, tek mark-printed (bayat sürüm aynı kimlikle güncel sürümle yinelenir)");
        s.Vm.SalesPushWarning.Should().Be("1 etiket başka bilgisayarda zaten basılmıştı; kâğıtları imha et.");
        s.Vm.PrintQueue.Should().BeEmpty();
        list.Rows.Select(r => r.Id).Should().Equal(N(c));
        s.Vm.OffBroadcastUnprintedCount.Should().Be(1);

        // c bugünkü yoldan basılır; sayaç sıfırda düğme gizlenir.
        s.Printer.OnPrint = null;
        list.Rows.Single().IsSelected = true;
        list.AddToQueue().Should().Be(1);
        await s.Vm.PrintCommand.ExecuteAsync(null);

        s.Printer.Calls.Should().HaveCount(2);
        s.Bed.LabelRepo.GetById(N(c))!.PrintedAt.Should().NotBeNull("komut yanıtından");
        list.Rows.Should().BeEmpty();
        s.Vm.OffBroadcastUnprintedCount.Should().Be(0);
        s.Vm.HasOffBroadcastUnprinted.Should().BeFalse("sıfırda düğme gizli");
        s.H.Dialogs.Shown.Should().BeEmpty("açılır pencere yok");

        s.Drawers.CloseTop().Should().BeTrue();
        await opened;
        s.Vm.OffBroadcastLabels.Should().BeNull("çekmece kapandı");
    });

    // W04 incelemesi: çekmeceler kipsiz, liste açıkken yayın başlatılabilir. Liste yalnız yayın dışında açılır; yayın
    // başlayınca kapanır. Kuyruk yeni yayından yüklendiği için listeden alınmış satır kuyruktan çıkar, listede yeniden
    // seçilebilir görünür.
    [Fact]
    public void YayinBaslayinca_ListeKapanir_KuyruktanCikanSecilebilir()
        => RunOnOwnDispatcher(async () =>
    {
        Guid a = default, b = default;
        using var s = BuildOffBroadcast(bed =>
        {
            var customer = bed.RemoteCustomer();
            var day = bed.Server.SeedOffBroadcastSession(Gun17);
            a = bed.RemoteOrder(day, customer, 120m, printed: false);
            b = bed.RemoteOrder(day, customer, 130m, printed: false);
        });
        s.H.Dialogs.ConfirmResult = _ => true;
        await s.Vm.EndStreamCommand.ExecuteAsync(null);

        var opened = s.Vm.OpenOffBroadcastLabelsCommand.ExecuteAsync(null);
        var list = s.Vm.OffBroadcastLabels!;
        var closeRequests = 0;
        list.CloseRequested += (_, _) => closeRequests++;
        list.Rows.Single(r => r.Id == N(a)).IsSelected = true;
        list.AddToQueue().Should().Be(1);
        s.Vm.PrintQueue.Select(r => r.Id).Should().Equal(N(a));
        list.Rows.Single(r => r.Id == N(a)).IsQueued.Should().BeTrue();

        s.Vm.StartStreamCommand.Execute(null);

        s.Vm.IsStreamActive.Should().BeTrue();
        closeRequests.Should().Be(1, "canlı yayın sürerken yayın dışı listesi açık kalmaz");
        s.Vm.PrintQueue.Select(r => r.Id).Should().NotContain(N(a), "kuyruk yeni yayından yüklendi");
        list.Rows.Select(r => r.Id).Should().BeEquivalentTo([N(a), N(b)]);
        list.Rows.Should().OnlyContain(r => !r.IsQueued && r.CanSelect, "kuyruktan çıkan satır yeniden seçilebilir");
        s.Vm.OffBroadcastUnprintedCount.Should().Be(2, "kuyruktan çıkmak basmak ya da iptal değildir");
        s.Bed.Server.CommandCalls.Should().BeEmpty("yayın başlatmak yayın dışı satırı iptal etmez");

        s.Drawers.CloseTop().Should().BeTrue();
        await opened;
        s.Vm.OffBroadcastLabels.Should().BeNull();
    });

    // W05 incelemesi: kartın "Ürün ekle"si satırları komut yanıtıyla yerele yazar; akış turu onları değişmemiş bulur ve
    // SalesChanged yükselmez. Sağ paneldeki "Yayın dışı (N)" kart kapanınca tazelenir (kartta yapılan iptal de düşer).
    [Fact]
    public void KarttanYayinDisiSatis_KartKapaninaSayacTazelenir()
        => RunOnOwnDispatcher(async () =>
    {
        using var s = BuildOffBroadcast();
        s.Bed.Server.OffBroadcastReady = true;
        var customer = s.Bed.SaleCustomer();
        var mug = Guid.NewGuid();
        s.Bed.Server.SeedSaleProduct(mug, "SK-202", "Kupa");
        s.Vm.OffBroadcastUnprintedCount.Should().Be(0);
        s.Vm.CustomerDetailSeam = async _ =>
        {
            var sale = await s.Bed.Router.AddOffBroadcastSaleAsync(
                new OrderDeck.App.Services.Sales.SalesOffBroadcastSaleRequest(N(customer),
                    [new OrderDeck.App.Services.Sales.SalesOffBroadcastSaleLine(N(mug), null, 120m, false)]));
            sale.Error.Should().BeNull();
            sale.Added.Should().ContainSingle();
        };
        var row = new OrderDeck.App.ViewModels.LabelViewModel(
            new Label("kuyruk-satiri", "oturum", N(customer), "tiktok", "alici_ornek", "Kupa", "SK-202", 120m, 1, null),
            isCustomerBlacklisted: false);

        await s.Vm.OpenCustomerDetailFromQueueCommand.ExecuteAsync(row);

        s.Vm.OffBroadcastUnprintedCount.Should().Be(1, "kart kapanınca sayaç tazelenir");
        s.Vm.HasOffBroadcastUnprinted.Should().BeTrue();
    });

    // M1 incelemesi: müşteri araması ve kara liste kartı kabuğun açılış yolundan (ShowCustomerDetailAsync) geçmeden açar.
    // Kartın yazımı komut yanıtıyla yerele iner, akış olayı üretmez; "Yayın dışı (N)" açılış yoluna değil yazıma bağlıdır.

    /// <summary>Kart çekmecesinin sahte yığını: "Ürün ekle" açılınca testin verdiği işi yapar.</summary>
    private sealed class ScriptedDrawers : IDrawerService
    {
        public Func<Task<bool>>? OnShow { get; set; }

        public Task<bool> ShowAsync(string title, Func<Drawer, object> buildContent) =>
            OnShow?.Invoke() ?? Task.FromResult(false);

        public bool CloseTop() => false;
    }

    /// <summary>Bakiye isteği için sessiz 404.</summary>
    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    /// <summary>Müşteri aramasının açtığı gibi kart: DI'daki görünüm modeli yüklenir ve çekmeceye konur; kabuğun açılış
    /// yolu koşmaz. Yönlendirici ve yerel katalog kopyası yatağınki.</summary>
    private static OrderDeck.App.ViewModels.CustomerDetailViewModel SearchOpenedCard(
        OffShell s, IDrawerService drawers, Guid customer)
    {
        var balanceApi = new LicenseApiClient(
            new HttpClient(new NotFoundHandler()) { BaseAddress = new Uri("https://stub") }, new LicenseTokenStore());
        var card = new OrderDeck.App.ViewModels.CustomerDetailViewModel(s.Bed.Customers, s.Bed.LabelRepo, s.Bed.Labels,
            new GiveawayRepository(s.Bed.Db), new StreamSessionService(s.Bed.Sessions, new SystemClock()), balanceApi,
            drawers, editor: s.Bed.Router, catalog: new CatalogReplicaRepository(s.Bed.Db));
        card.Load(N(customer)).Should().BeTrue();
        return card;
    }

    [Fact]
    public void AramadanAcilanKart_UrunEkle_SayacYazimlaTazelenir()
        => RunOnOwnDispatcher(async () =>
    {
        using var s = BuildOffBroadcast();
        s.Bed.Server.OffBroadcastReady = true;
        var customer = s.Bed.SaleCustomer();
        var mug = Guid.NewGuid();
        s.Bed.Server.SeedSaleProduct(mug, "SK00202", "Kupa");
        new CatalogReplicaRepository(s.Bed.Db).Replace(
            [new OrderDeck.Core.Catalog.CatalogProduct(N(mug), null, "SK00202", "SK00202", "Kupa", 120m, null,
                null, null, null, null, null, 0)],
            [new OrderDeck.Core.Catalog.CatalogVariant(N(Guid.NewGuid()), N(mug), null, null, null, true, 0)],
            [], []);
        s.Vm.OffBroadcastUnprintedCount.Should().Be(0);
        var drawers = new ScriptedDrawers();
        var card = SearchOpenedCard(s, drawers, customer);
        drawers.OnShow = async () =>
        {
            var sale = card.OffBroadcastSale!;
            sale.SearchText = "kupa";
            sale.AddCommand.Execute(sale.Results.Single());
            await sale.SaveCommand.ExecuteAsync(null);
            sale.Error.Should().BeNull();
            sale.IsSaved.Should().BeTrue();
            return true;
        };

        await card.AddOffBroadcastSaleCommand.ExecuteAsync(null);
        await Dispatcher.Yield(DispatcherPriority.Background);

        s.Bed.Server.CommandCalls.Should().ContainSingle(c => c.Command.Kind == "add-sale", "ön koşul: satış yazıldı");
        s.Vm.OffBroadcastUnprintedCount.Should().Be(1, "kartın satışı sayaca kabuğun açılış yolu olmadan da girer");
        s.Vm.HasOffBroadcastUnprinted.Should().BeTrue("liste düğmesi görünür");
    });

    [Fact]
    public void AramadanAcilanKart_Iptal_SayactanDuser()
        => RunOnOwnDispatcher(async () =>
    {
        Guid a = default, customer = default;
        using var s = BuildOffBroadcast(bed =>
        {
            customer = bed.SaleCustomer();
            var day = bed.Server.SeedOffBroadcastSession(Gun17);
            a = bed.RemoteOrder(day, customer, 120m, printed: false);
            bed.RemoteOrder(day, customer, 130m, printed: false);
        });
        s.Vm.OffBroadcastUnprintedCount.Should().Be(2);
        var card = SearchOpenedCard(s, new ScriptedDrawers(), customer);

        await card.CancelLabelsAsync([N(a)], CancelReasonCodes.Customer);
        await Dispatcher.Yield(DispatcherPriority.Background);

        s.Bed.LabelRepo.GetById(N(a))!.CancelledAt.Should().NotBeNull("ön koşul: iptal komut yanıtıyla yerele yazıldı");
        s.Vm.OffBroadcastUnprintedCount.Should().Be(1, "karttan iptal edilen yayın dışı satış sayaçtan düşer");
    });

    // m1 (PM kararı): yayın dışı listesinden kuyruğa alınmış satır "Seçilenleri Sil" (Delete) ve "Hepsini Temizle" ile
    // yalnız kuyruktan çıkar, "Yayın dışı" listesine döner: satış iptal edilmez, sunucuya komut gitmez, stok değişmez.
    // Yayın dışı satışın iptali müşteri kartının "İptal et"indedir. Canlı yayının kuyruk satırı bugünkü gibi iptal edilir.
    [Fact]
    public void KuyruktanSil_YayinDisiSatiriIptalEtmez_ListeyeDondurur()
        => RunOnOwnDispatcher(async () =>
    {
        Guid a = default, b = default;
        using var s = BuildOffBroadcast(bed =>
        {
            var customer = bed.RemoteCustomer();
            var day = bed.Server.SeedOffBroadcastSession(Gun17);
            a = bed.RemoteOrder(day, customer, 120m, printed: false);
            b = bed.RemoteOrder(day, customer, 130m, printed: false);
        });
        MainShellTestHarness.EnqueueLabel(s.Vm, "canli_alici", 100m);
        var live = s.Vm.PrintQueue.Single();
        s.Vm.EnqueueOffBroadcastLabels([N(a), N(b)]).Should().Be(2);

        // Hepsini Temizle, karışık kuyruk: onay yalnız canlı yayının satırını iptal edilecek sayar; reddedilince dokunulmaz.
        await s.Vm.ClearQueueCommand.ExecuteAsync(null);

        var asked = s.H.Dialogs.Confirmations.Should().ContainSingle().Subject.Message;
        asked.Should().Contain("Kuyruktaki 1 etiket iptal edilecek")
            .And.Contain("yayın dışı listesinden alınan 2 etiket listeye döner");
        s.Vm.PrintQueue.Should().HaveCount(3, "onay reddedildi");

        // Seçilenleri Sil, karışık seçim: canlı satır iptal edilir, yayın dışı satır listeye döner.
        s.Vm.SelectedQueueItems.Add(live);
        s.Vm.SelectedQueueItems.Add(s.Vm.PrintQueue.Single(r => r.Id == N(a)));
        await s.Vm.RemoveSelectedFromQueueCommand.ExecuteAsync(null);

        s.Vm.PrintQueue.Select(r => r.Id).Should().Equal(N(b));
        s.Vm.SelectedQueueItems.Should().BeEmpty();
        s.Bed.LabelRepo.GetById(live.Id)!.CancelReason.Should().Be(CancelReasonCodes.QueueRemoved,
            "canlı yayının kuyruk satırı bugünkü gibi iptal edilir");
        s.Bed.LabelRepo.GetById(N(a))!.CancelledAt.Should().BeNull("yayın dışı satış iptal edilmez");
        s.Vm.OffBroadcastUnprintedCount.Should().Be(2, "satır listeye döner");

        // Hepsini Temizle, yalnız yayın dışı satır: iptal edilecek satır yok, onay sorulmaz.
        await s.Vm.ClearQueueCommand.ExecuteAsync(null);

        s.Vm.PrintQueue.Should().BeEmpty();
        s.H.Dialogs.Confirmations.Should().HaveCount(1, "iptal edilecek satır yokken onay sorulmaz");
        s.Bed.LabelRepo.GetById(N(b))!.CancelledAt.Should().BeNull();
        s.Vm.OffBroadcastUnprintedCount.Should().Be(2);
        s.Bed.Server.CommandCalls.Should().BeEmpty("yayın dışı satışın iptali sunucuya gitmez");
        s.Bed.Server.AllOrders().Where(o => o.Row.Id == a || o.Row.Id == b)
            .Should().HaveCount(2).And.OnlyContain(o => o.Row.CancelledAt == null);
        s.H.Dialogs.Shown.Should().BeEmpty("açılır pencere yok");
    });
}
