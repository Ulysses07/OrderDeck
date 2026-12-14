using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Pages;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using OrderDeck.App.Views.Shell;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Storage;
using OrderDeck.Tests.Sync;
using OrderDeck.Tests.TestHelpers;
using static OrderDeck.App.ViewModels.BankTransferDecisionActions;

namespace OrderDeck.Tests.App;

public sealed class BankTransfersDrawerTests
{
    private const int Revision = 17;
    private static readonly DateTimeOffset At = new(2026, 6, 1, 10, 15, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(BankTransferLane.Approved, "approved", "Yayın devredilince bağlanacak")]
    [InlineData(BankTransferLane.Awaiting, "awaiting", null)]
    [InlineData(BankTransferLane.Unmatched, "unmatched", null)]
    [InlineData(BankTransferLane.Dismissed, "dismissed", null)]
    public void Devir_durumu_yalniz_onaylanan_havale_satirinda_gorunur(
        BankTransferLane lane, string state, string? expectedStatus)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var observed = TestBankStateSource.Observation();
            var approved = lane == BankTransferLane.Approved;
            var item = new BankTransferItem(Guid.NewGuid(), Revision, state, 60m, At,
                IbanMasked: null, Description: null, DescriptionPurged: false, Proposal: null, ManualCustomer: null,
                Layer: null, Candidates: [], AskReasons: [], Requests: null, DismissReason: null,
                DecidedAt: approved ? At : null, ApprovalSource: approved ? "bankhuman" : null,
                ApprovedBy: approved ? "owner" : null, PaymentId: approved ? Guid.NewGuid() : null,
                Customer: null, TransactionDeleted: false, ShipmentState: approved ? "waiting" : null,
                ShipmentReason: approved ? "sessionlive" : null, ShipmentDifference: null);
            var viewModel = new BankTransfersViewModel(() => observed, (_, requestedState, _, _) =>
                Task.FromResult(new BankApiResult<BankTransferPage>(
                    new BankTransferPage(requestedState == state ? [item] : [], null), 200, null)));
            var view = new BankTransfersView { DataContext = viewModel };
            viewModel.ActivateAsync().GetAwaiter().GetResult();
            viewModel.SelectLaneAsync(lane).GetAwaiter().GetResult();

            var window = WpfWait.OffScreenWindow(view, width: 560, height: 700);
            try
            {
                ThemeTestHost.Pump();
                var row = Assert.Single(VisualDescendants<Button>(view),
                    button => AutomationProperties.GetName(button) == "Havale ayrıntısını aç");
                var visibleTexts = VisualDescendants<TextBlock>(row)
                    .Where(text => text.IsVisible && !string.IsNullOrWhiteSpace(text.Text))
                    .Select(text => text.Text)
                    .ToArray();
                if (expectedStatus is null)
                    Assert.Equal(2, visibleTexts.Length); // Tutar ve tarih.
                else
                    Assert.Contains(expectedStatus, visibleTexts);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Null(error);
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(0, true, false)]
    [InlineData(0, false, false)]
    [InlineData(0, false, true)]
    public void Havale_karari_kargo_kartini_dogrulanmis_kalp_atisiyla_yeniler(
        int pendingCount, bool alreadyDecided, bool closeTab)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var initial = TestBankStateSource.Observation();
            using var db = new InMemorySqlite();
            new MigrationRunner(db).Run();
            using var sales = new FakeSalesServer { Bank = initial.Bank! with { ShippingPending = pendingCount } };
            using var salesTransport = new HttpMessageInvoker(sales, disposeHandler: false);
            var releaseHeartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var heartbeatReads = 0;
            using var salesHttp = new HttpClient(new FakeHttpMessageHandler(async request =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/sales/state", StringComparison.Ordinal)
                    && Interlocked.Increment(ref heartbeatReads) > 1)
                {
                    await releaseHeartbeat.Task.ConfigureAwait(false);
                    sales.Bank = initial.Bank! with { Awaiting = 0, ShippingPending = 1 };
                }
                return await salesTransport.SendAsync(request, CancellationToken.None).ConfigureAwait(false);
            })) { BaseAddress = new Uri("https://example.invalid") };
            var license = new HeartbeatLicense(sales.Lisans);
            var settings = new AppSettings();
            var state = new SalesSyncStateService(new LicenseApiClient(salesHttp, new LicenseTokenStore()),
                TestSalesEnvelope.For(db, license), new ReplicaIdentityRepository(db), new SalesSyncStateRepository(db),
                license, () => settings, NullLogger<SalesSyncStateService>.Instance,
                () => (initial.AccountId, initial.AuthGeneration));
            Assert.Equal(SalesStateTourOutcome.Ok,
                Task.Run(() => state.TourOnceAsync(CancellationToken.None)).GetAwaiter().GetResult());
            var source = new SalesSyncBankStateSource(state);
            var observed = Assert.IsType<BankStateObservation>(source.CurrentBankState);
            var customer = new BankCustomerRef(Guid.NewGuid().ToString("N"), null, null);
            var transfer = new BankTransferItem(Guid.NewGuid(), Revision, "awaiting", 60m, At,
                IbanMasked: null, Description: null, DescriptionPurged: false, Proposal: customer, ManualCustomer: null,
                Layer: null, Candidates: [], AskReasons: [], Requests: new BankRequestsDto(false, [], [], []),
                DismissReason: null, DecidedAt: null, ApprovalSource: null, ApprovedBy: null, PaymentId: null,
                Customer: null, TransactionDeleted: false, ShipmentState: null, ShipmentReason: null,
                ShipmentDifference: null);
            var existingStep = new ShippingStepItemDto(Guid.NewGuid(), 1, "needsdecision", "shortage", null,
                Guid.NewGuid(), 30m, customer, null, 1, false, true, ["normal"], null, null, At);
            var addedStep = existingStep with { Id = Guid.NewGuid(), PaymentId = Guid.NewGuid(), Amount = transfer.Amount };
            const string bankPath = "/api/panel/bank-transfers";
            var confirmPath = $"{bankPath}/{transfer.Id:D}/confirm";
            var decisionSubmitted = false;
            var shippingReads = 0;
            var transferReads = 0;
            var detailReads = 0;
            var handler = new FakeHttpMessageHandler(request =>
            {
                var path = request.RequestUri!.PathAndQuery;
                if (request.Method == HttpMethod.Get
                    && path == $"{bankPath}/{transfer.Id:D}/requests?wpfCustomerId={Guid.Parse(customer.Id):D}")
                {
                    detailReads++;
                    return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(transfer.Requests));
                }
                if (request.Method == HttpMethod.Post && path == confirmPath)
                {
                    decisionSubmitted = true;
                    return alreadyDecided
                        ? FakeHttpMessageHandler.Problem(409, "already-decided")
                        : FakeHttpMessageHandler.Json(200,
                            JsonSerializer.Serialize(new BankDecisionResultDto("approved", Revision + 1)));
                }
                if (request.Method == HttpMethod.Get && path == bankPath + "/shipping-steps?state=pending")
                {
                    shippingReads++;
                    var page = new ShippingStepListDto(pendingCount == 0
                        ? [addedStep] : decisionSubmitted ? [existingStep, addedStep] : [existingStep]);
                    return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(page));
                }
                if (request.Method == HttpMethod.Get && path == bankPath + "?state=awaiting&take=50")
                {
                    transferReads++;
                    var page = new BankTransferPage(decisionSubmitted ? [] : [transfer], null);
                    return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(page));
                }
                throw new InvalidOperationException($"Unexpected bank request: {request.Method} {path}");
            });
            using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid") };
            var auth = new AuthRecord(observed.AccountId, "", "", $"fixture-{Guid.NewGuid():N}",
                observed.ObservedAt.AddHours(1));
            var api = new LicenseApiClient(http, new LicenseTokenStore(), http)
            {
                GetBankAuthSnapshot = () => (auth, observed.AuthGeneration),
                StartBankRetry = (generation, send) => generation == observed.AuthGeneration ? send(auth) : null,
            };
            var stack = new DrawerStack();
            using var harness = MainShellTestHarness.Build(drawers: stack, bankStateSource: source,
                gelenOdemelerFactory: manual => new GelenOdemelerViewModel(manual, () => source.CurrentBankState, api));
            var openPayments = harness.Vm.OpenDekontEkleCommand.ExecuteAsync(null);
            var paymentsDrawer = Assert.Single(stack.Items);
            try
            {
                var view = Assert.IsType<GelenOdemelerDrawer>(paymentsDrawer.Content);
                var payments = Assert.IsType<GelenOdemelerViewModel>(view.DataContext);
                var transfers = Assert.IsType<BankTransfersViewModel>(payments.BankTransfers);
                var shipping = Assert.IsType<BankShippingStepsViewModel>(transfers.ShippingSteps);
                Assert.True(WpfWait.Until(() => !transfers.IsLoading && !shipping.IsLoading));
                var listedTransfer = Assert.Single(transfers.Rows);
                Assert.Equal(pendingCount, shipping.PendingCount);
                Assert.Equal(pendingCount > 0, shipping.HasCard);
                Assert.Equal(pendingCount > 0 ? 1 : 0, shippingReads);
                Assert.Equal(1, Volatile.Read(ref heartbeatReads));
                Guid[] initialSteps = pendingCount > 0 ? [existingStep.Id] : [];
                Assert.Equal(initialSteps, shipping.Rows.Select(row => row.Step.Id));

                _ = transfers.OpenDetailsCommand.ExecuteAsync(listedTransfer);
                var detail = Assert.IsType<BankTransferDecisionDrawer>(stack.Top!.Content);
                var detailVm = Assert.IsType<BankTransferDecisionViewModel>(detail.DataContext);
                WaitFor(detailVm.InitializeAsync());
                var actionPanel = Assert.IsType<StackPanel>(detail.FindName("ActionPanel"));
                var actions = Assert.IsType<BankTransferDecisionActions>(actionPanel.DataContext);
                Assert.True(actions.CanConfirm);
                var completion = actions.ConfirmAsync();
                var needsHeartbeat = pendingCount == 0 && !alreadyDecided;
                if (needsHeartbeat)
                {
                    Assert.True(WpfWait.Until(() => Volatile.Read(ref heartbeatReads) == 2 || completion.IsCompleted));
                    Assert.Equal(2, Volatile.Read(ref heartbeatReads));
                    Assert.False(shipping.HasCard);
                    Assert.Empty(shipping.Rows);
                    Assert.Equal(0, shippingReads);
                    if (closeTab)
                        payments.SelectedTabIndex = 1;
                    releaseHeartbeat.SetResult();
                }
                Assert.True(WpfWait.Until(() => completion.IsCompleted));
                completion.GetAwaiter().GetResult();

                if (closeTab)
                {
                    Assert.True(WpfWait.Until(() => payments.BankState?.Bank?.ShippingPending == 1));
                    Assert.False(shipping.HasCard);
                    Assert.Empty(shipping.Rows);
                    Assert.Equal(0, shippingReads);
                    Assert.Equal(2, Volatile.Read(ref heartbeatReads));
                    return;
                }

                var expectedNotice = alreadyDecided ? "Başka yerde yanıtlandı" : "Havale onaylandı.";
                var expectedReads = needsHeartbeat ? 1 : pendingCount > 0 ? 2 : 0;
                Assert.True(WpfWait.Until(() => shippingReads == expectedReads && !shipping.IsLoading));
                Assert.Equal(expectedNotice, transfers.DecisionNotice);
                Assert.Equal(2, transferReads);
                Assert.Equal(1, detailReads);
                Assert.Empty(transfers.Rows);
                Assert.Equal(needsHeartbeat ? 2 : 1, Volatile.Read(ref heartbeatReads));
                Assert.Equal(needsHeartbeat ? 1 : pendingCount, shipping.PendingCount);
                Assert.Equal(needsHeartbeat || pendingCount > 0, shipping.HasCard);
                Guid[] expectedSteps = needsHeartbeat ? [addedStep.Id]
                    : pendingCount > 0 ? [existingStep.Id, addedStep.Id] : [];
                Assert.Equal(expectedSteps, shipping.Rows.Select(row => row.Step.Id));
            }
            finally
            {
                releaseHeartbeat.TrySetResult();
                paymentsDrawer.Close(false);
                Assert.True(WpfWait.Until(() => openPayments.IsCompletedSuccessfully));
            }
        });

        Assert.Null(error);
    }

    [Theory]
    [InlineData("ilk adaylar", false)]
    [InlineData("karar", false)]
    [InlineData("karar", true)]
    [InlineData("kart", false)]
    [InlineData("yeni adaylar", false)]
    [InlineData("yeni adaylar", true)]
    [InlineData("yenilenen seçici", false)]
    public void Banka_kargo_secimi_ortulunce_beklemez_ve_sayac_sifirlaninca_ust_gorunumu_kapatmaz(
        string stage, bool page) => CheckShippingDecision(stage, page);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Onaydan_hemen_sonra_ortulen_banka_secicisi_karari_bir_kez_gonderir(bool page) =>
        CheckShippingDecision("onay", page);

    [Theory]
    [InlineData("onay", 409, false)]
    [InlineData("karar", 200, false)]
    [InlineData("karar", 400, false)]
    [InlineData("karar", 409, false)]
    [InlineData("karar", 0, false)]
    [InlineData("kart", 200, false)]
    [InlineData("kart", 409, false)]
    [InlineData("yeni adaylar", 409, false)]
    [InlineData("yenilenen seçici", 409, false)]
    [InlineData("karar", 200, true)]
    [InlineData("karar", 0, true)]
    [InlineData("kart", 409, true)]
    [InlineData("yeni adaylar", 409, true)]
    public void Banka_kargo_kararinda_zorunlu_kapanis_sonucu_yalniz_ayni_hesaba_bir_kez_iletir(
        string stage, int status, bool accountChanged) =>
        CheckShippingDecision(stage, page: false, forceClose: true, status: status, accountChanged: accountChanged);

    [Fact]
    public void Bayat_kararda_sayac_olayi_beklerken_serit_kaybolan_karti_acmayi_onermez() =>
        CheckShippingDecision("kart", page: true, countCleared: true);

    [Theory]
    [InlineData("hesap", null)]
    [InlineData("hesap", "Kargo kararı uygulandı.")]
    [InlineData("oturum", "Satış uyarısı.")]
    [InlineData("lisans", "Satış uyarısı.")]
    [InlineData("lisans seçimi", "Satış uyarısı.")]
    [InlineData("kopya", "Satış uyarısı.")]
    public void Kapsam_degisince_seritten_yalniz_eski_banka_karari_kaldirilir(string change, string? salesNote) =>
        CheckShippingDecision("karar", page: false, forceClose: true, status: 200, afterDelivery: (shell, scope, publish) =>
        {
            const string decision = "Kargo kararı uygulandı.";
            if (salesNote is not null) shell.ShowSalesNotice([], [salesNote]);
            var same = scope with
            {
                Bank = scope.Bank! with { ShippingPending = 0 },
                ObservedAt = scope.ObservedAt.AddSeconds(30),
            };
            publish(same);
            Assert.Equal(salesNote is null || salesNote == decision ? decision : $"{decision} {salesNote}",
                shell.SalesPushWarning);

            publish(change switch
            {
                "hesap" => same with { AccountId = Guid.NewGuid() },
                "oturum" => same with { AuthGeneration = same.AuthGeneration + 1 },
                "lisans" => same with { LicenseId = Guid.NewGuid() },
                "lisans seçimi" => same with { LicenseGeneration = same.LicenseGeneration + 1 },
                "kopya" => same with { ReplicaId = Guid.NewGuid() },
                _ => throw new ArgumentOutOfRangeException(nameof(change)),
            });
            Assert.Equal(salesNote, shell.SalesPushWarning);
            publish(scope);
            Assert.Equal(salesNote, shell.SalesPushWarning);
        });

    private static void CheckShippingDecision(string stage, bool page, bool forceClose = false,
        int status = 409, bool accountChanged = false, bool countCleared = false,
        Action<MainShellViewModel, BankStateObservation, Action<BankStateObservation>>? afterDelivery = null)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var initial = TestBankStateSource.Observation();
            var observed = initial with { Bank = initial.Bank! with { ShippingPending = 1 } };
            var source = new Mock<IBankStateSource>();
            source.SetupGet(s => s.CurrentBankState).Returns(() => observed);
            var scope = observed;
            source.Setup(s => s.IsBankPostIdentityCurrent(scope, null))
                .Returns(() => BankShippingStepsViewModel.IsScopeCurrent(scope, observed));
            var settings = new Mock<IShippingSettingsProvider>();
            settings.Setup(s => s.Current()).Returns(new ShippingSnapshot(new ShippingSettings(), 1, true));

            var customer = new BankCustomerRef(Guid.NewGuid().ToString("N"), null, null);
            var step = new ShippingStepItemDto(Guid.NewGuid(), 1, "needsdecision", "orderschanged", null,
                Guid.NewGuid(), 60m, customer, null, 1, false, true, ["normal"], null, null, At);
            var stream = new ShippingStreamDto(Guid.NewGuid(), At, false, 1, 60m);
            var order = new ShippingCandidateDto(Guid.NewGuid(), 1, customer.Id, "tiktok", null, 60m,
                stream.Id, false, true, false, false, false, false);
            var candidates = new ShippingCandidatesDto(1, "orderschanged", step.Amount, new(null, null, false),
                [stream], [order], new("request", [order.Id]), null, null, null);
            const string bankPath = "/api/panel/bank-transfers";
            var stepPath = $"{bankPath}/shipping-steps/{step.Id:D}";
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cards = 0;
            var reads = 0;
            var posts = 0;
            ShippingDecideRequest? sent = null;
            async Task HoldAsync(string current)
            {
                if (current != stage) return;
                arrived.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }
            var handler = new FakeHttpMessageHandler(async request =>
            {
                var path = request.RequestUri!.PathAndQuery;
                if (request.Method == HttpMethod.Get && path == bankPath + "?state=awaiting&take=50")
                    return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new BankTransferPage([], null)));
                if (request.Method == HttpMethod.Get && path == bankPath + "/shipping-steps?state=pending")
                {
                    if (Interlocked.Increment(ref cards) == 2) await HoldAsync("kart").ConfigureAwait(false);
                    return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new ShippingStepListDto([step])));
                }
                if (request.Method == HttpMethod.Get && path == stepPath + "/candidates")
                {
                    var version = Interlocked.Increment(ref reads);
                    await HoldAsync(version == 1 ? "ilk adaylar" : "yeni adaylar").ConfigureAwait(false);
                    return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(candidates with { StepVersion = version }));
                }
                if (request.Method == HttpMethod.Post && path == stepPath + "/decide")
                {
                    Interlocked.Increment(ref posts);
                    sent = await JsonSerializer.DeserializeAsync<ShippingDecideRequest>(
                        await request.Content!.ReadAsStreamAsync().ConfigureAwait(false), JsonSerializerOptions.Web)
                        .ConfigureAwait(false);
                    await HoldAsync("karar").ConfigureAwait(false);
                    return status switch
                    {
                        0 => throw new HttpRequestException(),
                        200 => FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new ShippingDecideResultDto(
                            "bound", null, 2, false, false, null, null, 60m, customer.Id, "normal", 0m))),
                        400 => FakeHttpMessageHandler.Problem(400, "invalid-decision"),
                        _ => FakeHttpMessageHandler.Problem(409, "stale"),
                    };
                }
                throw new InvalidOperationException("Beklenmeyen banka isteği.");
            });
            using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid") };
            var auth = new AuthRecord(initial.AccountId, "", "", $"fixture-{Guid.NewGuid():N}", DateTimeOffset.UtcNow.AddHours(1));
            var api = new LicenseApiClient(http, new LicenseTokenStore(), http)
            {
                GetBankAuthSnapshot = () => (auth, initial.AuthGeneration),
                StartBankRetry = (generation, send) => generation == initial.AuthGeneration ? send(auth) : null,
            };
            var stack = new DrawerStack();
            if (forceClose) stack.ShowAsync("Alt çekmece", _ => new Grid());
            var pages = new PageStack();
            using var harness = MainShellTestHarness.Build(drawers: stack, pages: pages, bankStateSource: source.Object,
                gelenOdemelerFactory: manual => new GelenOdemelerViewModel(manual, () => observed, api, settings.Object));
            var opening = harness.Vm.OpenDekontEkleCommand.ExecuteAsync(null);
            var owner = forceClose ? stack.Top! : Assert.Single(stack.Items);
            var payments = Assert.IsType<GelenOdemelerViewModel>(Assert.IsType<GelenOdemelerDrawer>(owner.Content).DataContext);
            var shipping = Assert.IsType<BankShippingStepsViewModel>(payments.BankTransfers!.ShippingSteps);
            var window = WpfWait.OffScreenWindow(new DrawerHost { DataContext = stack }, 440, 740);
            try
            {
                Assert.True(WpfWait.Until(() => !shipping.IsLoading));
                var decision = shipping.OpenStepCommand.ExecuteAsync(Assert.Single(shipping.Rows));
                var submitted = stage != "ilk adaylar";
                var renewed = stage == "yenilenen seçici";
                if (submitted)
                {
                    Assert.True(WpfWait.Until(() => stack.Top?.Content is ShipmentOrderSelectionDrawer));
                    var selector = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
                    ThemeTestHost.Pump();
                    window.UpdateLayout();
                    var submit = Assert.Single(VisualDescendants<Button>(selector), b => Equals(b.Content, "Normal"));
                    Assert.True(submit.IsEnabled);
                    submit.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, submit));
                    if (renewed)
                    {
                        Assert.True(WpfWait.Until(() => selector.DataContext is ShipmentOrderSelectionViewModel { IsStale: true }));
                        Assert.False(Assert.IsType<ShipmentOrderSelectionViewModel>(selector.DataContext).CanSubmit);
                    }
                }
                // Onay ile gönderim arasına Dispatcher kuyruğunu işletmeden gir.
                if (stage == "onay") Assert.Equal(0, Volatile.Read(ref posts));
                else if (!renewed) Assert.True(WpfWait.Until(() => arrived.Task.IsCompleted));
                var selection = submitted ? stack.Top!.Completion : null;
                if (forceClose)
                {
                    Assert.Null(harness.Vm.SalesPushWarning);
                    if (accountChanged) observed = observed with { AuthGeneration = observed.AuthGeneration + 1 };
                    stack.Items[0].Close(false);
                    Assert.Empty(stack.Items);
                    if (afterDelivery is not null) pages.ShowAsync("account", "Hesap", _ => new Grid());
                    release.SetResult();
                    Assert.True(WpfWait.Until(() => decision.IsCompletedSuccessfully && opening.IsCompletedSuccessfully));
                    Assert.False(shipping.IsDecisionActive);
                    Assert.Null(shipping.Notice);
                    Assert.Equal(stage == "onay" ? 0 : 1, posts);
                    Assert.Equal(stage is "kart" or "yeni adaylar" || renewed ? 2 : 1, cards);
                    Assert.Equal(stage == "yeni adaylar" || renewed ? 2 : 1, reads);
                    var expected = status switch
                    {
                        _ when accountChanged || renewed => null,
                        _ when stage == "onay" => "Kargo kararı gönderilmedi. Havaleler'de güncel durumu kontrol edin.",
                        200 => "Kargo kararı uygulandı.",
                        400 => "Kargo kararı kabul edilmedi. Güncel kartı açıp yeniden kontrol edin.",
                        409 => "Bilgi değişti, yenilendi. Kargo kararı uygulanmadı. Havaleler'de güncel durumu kontrol edin.",
                        _ => "Kargo işleminin sonucu doğrulanamadı. Güncel durumu kontrol edin.",
                    };
                    Assert.Equal(expected, harness.Vm.SalesPushWarning);
                    if (afterDelivery is not null)
                    {
                        afterDelivery(harness.Vm, scope, state =>
                        {
                            observed = state;
                            source.Raise(s => s.BankStateChanged += null, EventArgs.Empty);
                        });
                        Assert.True(pages.Back());
                    }
                    harness.Vm.DismissSalesPushWarningCommand.Execute(null);
                    ThemeTestHost.Pump();
                    Assert.Null(harness.Vm.SalesPushWarning);
                    Assert.Empty(stack.Items);
                    return;
                }
                var cover = page
                    ? pages.ShowAsync("history", "Yayın Geçmişi", _ => new Grid())
                    : stack.ShowAsync("Müşteriler", _ => new Grid());
                if (countCleared)
                {
                    // Gözlem güncel, sayaç olayı henüz çekmeceye ulaşmadı.
                    observed = observed with { Bank = observed.Bank! with { ShippingPending = 0 } };
                    Assert.True(shipping.HasCard);
                }
                release.SetResult();
                if (!renewed) Assert.True(WpfWait.Until(() => decision.IsCompletedSuccessfully));
                Assert.False(cover.IsCompleted);
                Assert.Equal(renewed ? "Bilgi değişti, yenilendi" : null, shipping.Notice);
                var staleNotice = countCleared
                    ? "Bilgi değişti, yenilendi. Kargo kararı uygulanmadı. Havaleler'de güncel durumu kontrol edin."
                    : "Bilgi değişti, yenilendi. Kargo kararı uygulanmadı. Havaleler'de kargo kartını yeniden açın.";
                Assert.Equal(submitted && !renewed ? staleNotice : null, harness.Vm.SalesPushWarning);
                Assert.Equal(submitted, shipping.NeedsFreshSelection(step.Id));
                harness.Vm.DismissSalesPushWarningCommand.Execute(null);

                observed = observed with { Bank = observed.Bank! with { ShippingPending = 0 } };
                source.Raise(s => s.BankStateChanged += null, EventArgs.Empty);
                Assert.True(WpfWait.Until(() => decision.IsCompletedSuccessfully));
                Assert.False(shipping.IsDecisionActive);
                if (selection is not null)
                {
                    Assert.True(selection.IsCompletedSuccessfully);
                    Assert.False(selection.GetAwaiter().GetResult());
                }
                Assert.Empty(shipping.Rows);
                Assert.False(cover.IsCompleted);
                Assert.Equal(page ? owner.Title : "Müşteriler", stack.Top!.Title);
                Assert.True(page ? pages.Back() : stack.CloseTop());
                Assert.Same(owner, Assert.Single(stack.Items));
                Assert.True(stack.CloseTop());
                Assert.True(WpfWait.Until(() => opening.IsCompletedSuccessfully));
                Assert.Null(harness.Vm.SalesPushWarning);
                Assert.Equal(submitted ? 1 : 0, posts);
                if (submitted)
                {
                    var request = Assert.IsType<ShippingDecideRequest>(sent);
                    Assert.Equal("normal", request.Decision);
                    Assert.Equal(candidates.StepVersion, request.StepVersion);
                    Assert.Equal(new ShippingOrderTokenDto(order.Id, order.Version), Assert.Single(request.OrderIds!));
                }
                Assert.Equal(submitted ? 2 : 1, cards);
                Assert.Equal(stage is "yeni adaylar" or "yenilenen seçici" ? 2 : 1, reads);
            }
            finally
            {
                release.TrySetResult();
                window.Close();
            }
        });
        Assert.Null(error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AcikHavale_SatisTurundaOnaylananDekontu_SecimleriDegistirmedenBildirir(bool picked)
    {
        using var fixture = new Fixture();
        var other = new BankCustomerRef(Guid.NewGuid().ToString("N"), null, null);
        var request = fixture.Request with { Selected = false };
        var initial = fixture.Detail.OpenedItem with
        {
            Candidates = [other], Requests = new(false, [request], [fixture.Receipt], [])
        };
        var customer = picked ? other : initial.Proposal!;
        var approved = fixture.Receipt with { Status = "approved", Customer = customer };
        var details = initial.Requests!;
        var screen = new DecisionScreen(initial);
        var reads = 0;
        screen.Respond = message =>
        {
            Assert.Equal(HttpMethod.Get, message.Method);
            Assert.EndsWith($"/requests?wpfCustomerId={Guid.Parse(customer.Id):D}", message.RequestUri!.PathAndQuery);
            reads++;
            return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(details));
        };

        screen.Run((_, payments, vm) =>
        {
            if (picked) WaitFor(vm.SelectCustomerAsync(Guid.Parse(other.Id)));
            Assert.Null(vm.ReceiptNotice);
            var choice = Assert.Single(vm.Requests);
            choice.IsSelected = true;
            details = new(false, [request with { Version = request.Version + 1 }], [approved], []);
            screen.Item = initial with
            {
                DecisionRevision = Revision + 1,
                Requests = picked ? initial.Requests : details
            };
            screen.PublishNext();
            Assert.True(WpfWait.Until(() => !payments.BankTransfers!.IsLoading && vm.ReceiptNotice is not null));

            Assert.Contains("iki ayrı ödeme", vm.ReceiptNotice);
            Assert.Contains("Bu dekontun havalesi", vm.ReceiptNotice);
            Assert.Equal(approved, Assert.Single(vm.Receipts));
            Assert.Same(choice, Assert.Single(vm.Requests));
            Assert.True(vm.TryBuildConfirm(Guid.NewGuid(), out var intent));
            Assert.Equal(Revision, intent!.Request.DecisionRevision);
            Assert.Equal(customer.Id, intent.Request.WpfCustomerId);
            Assert.Null(intent.Request.ReceiptPaymentId);
            Assert.Equal(new BankConfirmRequestRow(request.RecordId, request.Version),
                Assert.Single(intent.Request.PaymentRequests!));
            Assert.Equal(picked ? 2 : 1, reads);

            WaitFor(vm.SelectReceiptAsync(approved));
            Assert.Null(vm.ReceiptNotice);
            Assert.Equal(approved, vm.SelectedReceipt);
        });
    }

    [Fact]
    public void AcikHavale_SatisTuru_SeciliDekontuSessizceDuzEveteCevirmez()
    {
        using var fixture = new Fixture();
        var initial = fixture.Detail.OpenedItem;
        var screen = new DecisionScreen(initial);
        screen.Respond = message =>
        {
            Assert.Equal(HttpMethod.Get, message.Method);
            Assert.EndsWith($"/requests?wpfCustomerId={fixture.CustomerId:D}", message.RequestUri!.PathAndQuery);
            return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(screen.Item.Requests));
        };
        screen.Run((shell, payments, vm) =>
        {
            var view = Assert.IsType<BankTransferDecisionDrawer>(screen.Stack.Top!.Content);
            var window = WpfWait.OffScreenWindow(view, 560, 700);
            try
            {
                ThemeTestHost.Pump();
                var list = Assert.Single(VisualDescendants<ListBox>(view),
                    box => AutomationProperties.GetName(box) == "Aday dekontlar");
                list.SetCurrentValue(Selector.SelectedItemProperty, Assert.Single(vm.Receipts));
                ThemeTestHost.Pump();
                Assert.Equal(fixture.Receipt, vm.SelectedReceipt);
                var another = fixture.Receipt with { PaymentId = Guid.NewGuid(), Status = "approved" };
                screen.Item = initial with { Requests = new(false, [], [fixture.Receipt, another], []) };
                screen.PublishNext();
                Assert.True(WpfWait.Until(() => !payments.BankTransfers!.IsLoading && list.Items.Count == 2));
                Assert.Equal(fixture.Receipt, list.SelectedItem);
                Assert.Equal(fixture.Receipt, vm.SelectedReceipt);
                Assert.True(vm.TryBuildConfirm(Guid.NewGuid(), out var intent));
                Assert.Equal(fixture.Receipt.PaymentId, intent!.Request.ReceiptPaymentId);
                Assert.Equal("pending", intent.Request.ReceiptStatus);

                screen.Item = initial with { Requests = new(false, [], [another], []) };
                screen.PublishNext();
                Assert.True(WpfWait.Until(() => !payments.BankTransfers!.IsLoading
                    && vm.RequestNotice?.Contains("Dekont bilgisi değişti", StringComparison.Ordinal) == true));
                Assert.False(vm.CanConfirm);
                Assert.False(vm.TryBuildConfirm(Guid.NewGuid(), out _));
                Assert.Contains("Dekont bilgisi değişti", vm.RequestNotice);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void SilinenMusteri_AyniGozlemdeYenidenAcilanSatirda_GeriGelmez()
    {
        using var fixture = new Fixture();
        var initial = fixture.Detail.OpenedItem;
        var other = new BankCustomerRef(Guid.NewGuid().ToString("N"), null, null);
        var screen = new DecisionScreen(initial with
        {
            ManualCustomer = initial.Proposal, Candidates = [initial.Proposal!, other]
        });
        screen.Respond = message =>
        {
            Assert.Equal(HttpMethod.Get, message.Method);
            Assert.EndsWith($"/requests?wpfCustomerId={fixture.CustomerId:D}", message.RequestUri!.PathAndQuery);
            return FakeHttpMessageHandler.Problem(409, "wpf-customer-purged");
        };

        screen.Run((shell, payments, vm) =>
        {
            Assert.True(vm.CanConfirm);
            WaitFor(vm.SelectCustomerAsync(fixture.CustomerId));
            Assert.Null(vm.Proposal);
            screen.Stack.CloseTop();
            WaitFor(screen.Opening!);
            var list = payments.BankTransfers!;
            var row = Assert.Single(list.Rows);
            Assert.Null(row.Proposal);
            Assert.Null(row.ManualCustomer);
            Assert.Equal(other, Assert.Single(row.Candidates));
            Assert.Null(row.Requests);
            var reopened = screen.OpenDetail(list);
            Assert.Null(reopened.SelectedCustomer);
            Assert.Empty(reopened.Requests);
            Assert.Empty(reopened.Receipts);
            Assert.False(reopened.TryBuildConfirm(Guid.NewGuid(), out _));
            Assert.Equal(1, screen.PageReads);
        });
    }

    [Theory]
    [InlineData("gizli")]
    [InlineData("açık")]
    [InlineData("hesap")]
    public void SorularKapali_OkumaCakismasi_YalnizGizlenenSekmedenAyniHesabinSeridineTasinir(string state)
    {
        using var fixture = new Fixture();
        var screen = new DecisionScreen(fixture.Detail.OpenedItem);
        screen.Respond = message =>
        {
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.EndsWith("/customers", message.RequestUri!.AbsolutePath);
            return FakeHttpMessageHandler.Problem(409, "questions-off");
        };
        screen.OnRefresh = () =>
        {
            var old = screen.CurrentBankState;
            screen.Publish(old with
            {
                AccountId = state == "hesap" ? Guid.NewGuid() : old.AccountId,
                Bank = old.Bank! with { Enabled = false, Revertable = state == "açık", Awaiting = 0 }
            });
        };

        screen.Run((shell, payments, vm) =>
        {
            vm.SearchText = "aday";
            WaitFor(vm.SearchCustomersAsync());
            WaitFor(screen.Opening!);
            Assert.Single(screen.Stack.Items);
            Assert.Equal(state == "açık", payments.IsHavalelerActive);
            if (state == "açık") Assert.Equal("Havale soruları kapalı.", payments.BankTransfers!.Status);
            else Assert.False(payments.HasBankTransfers);
            Assert.Equal(state == "gizli" ? "Havale soruları kapalı" : null, shell.SalesPushWarning);
            shell.DismissSalesPushWarningCommand.Execute(null);
            screen.PublishNext();
            ThemeTestHost.Pump();
            Assert.Null(shell.SalesPushWarning);
        });
    }

    private static void WaitFor(Task task)
    {
        Assert.True(WpfWait.Until(() => task.IsCompleted));
        task.GetAwaiter().GetResult();
    }

    private sealed class DecisionScreen(BankTransferItem item) : IBankStateSource
    {
        public BankTransferItem Item { get; set; } = item;
        public BankStateObservation CurrentBankState { get; private set; } = TestBankStateSource.Observation() with
        {
            Bank = new BankCountDto(true, false, false, 1, 0, At, 0, 0, false, true)
        };
        public event EventHandler? BankStateChanged;
        public DrawerStack Stack { get; } = new();
        public Task? Opening { get; private set; }
        public Func<HttpRequestMessage, HttpResponseMessage>? Respond { get; set; }
        public Action? OnRefresh { get; set; }
        public int PageReads { get; private set; }

        public bool IsBankPostIdentityCurrent(BankStateObservation scope, DbWrite? write = null) =>
            BankShippingStepsViewModel.IsScopeCurrent(scope, CurrentBankState);

        public Task RefreshAsync()
        {
            OnRefresh?.Invoke();
            return Task.CompletedTask;
        }

        public void PublishNext() =>
            Publish(CurrentBankState with { ObservedAt = CurrentBankState.ObservedAt.AddSeconds(30) });

        public void Publish(BankStateObservation next)
        {
            CurrentBankState = next;
            BankStateChanged?.Invoke(this, EventArgs.Empty);
        }

        public BankTransferDecisionViewModel OpenDetail(BankTransfersViewModel list)
        {
            Assert.True(WpfWait.Until(() => !list.IsLoading));
            Opening = list.OpenDetailsCommand.ExecuteAsync(Assert.Single(list.Rows));
            var drawer = Assert.IsType<BankTransferDecisionDrawer>(Stack.Top!.Content);
            var vm = Assert.IsType<BankTransferDecisionViewModel>(drawer.DataContext);
            WaitFor(vm.InitializeAsync());
            return vm;
        }

        public void Run(Action<MainShellViewModel, GelenOdemelerViewModel, BankTransferDecisionViewModel> check)
        {
            var error = ThemeTestHost.RunOnSta(() =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                var openingDetails = true;
                var handler = new FakeHttpMessageHandler(request =>
                {
                    const string path = "/api/panel/bank-transfers?state=";
                    if (request.Method == HttpMethod.Get && request.RequestUri!.PathAndQuery == path + "awaiting&take=50")
                    {
                        PageReads++;
                        return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new BankTransferPage([Item], null)));
                    }
                    if (request.Method == HttpMethod.Get && request.RequestUri!.PathAndQuery == path + "approved&take=50")
                        return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new BankTransferPage([], null)));
                    if (openingDetails && request.Method == HttpMethod.Get && Item.Proposal is { } proposal
                        && request.RequestUri!.PathAndQuery ==
                            $"/api/panel/bank-transfers/{Item.Id:D}/requests?wpfCustomerId={Guid.Parse(proposal.Id):D}")
                    {
                        openingDetails = false;
                        return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(Item.Requests));
                    }
                    return Respond?.Invoke(request) ?? throw new InvalidOperationException("Beklenmeyen banka isteği.");
                });
                using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid") };
                var scope = CurrentBankState;
                var auth = new AuthRecord(scope.AccountId, "", "", $"fixture-{Guid.NewGuid():N}", DateTimeOffset.UtcNow.AddHours(1));
                var api = new LicenseApiClient(http, new LicenseTokenStore(), http)
                {
                    GetBankAuthSnapshot = () => (auth, scope.AuthGeneration),
                    StartBankRetry = (generation, send) => generation == scope.AuthGeneration ? send(auth) : null
                };
                using var harness = MainShellTestHarness.Build(drawers: Stack, bankStateSource: this,
                    gelenOdemelerFactory: manual => new GelenOdemelerViewModel(manual, () => CurrentBankState, api));
                var opening = harness.Vm.OpenDekontEkleCommand.ExecuteAsync(null);
                var owner = Assert.Single(Stack.Items);
                try
                {
                    var payments = Assert.IsType<GelenOdemelerViewModel>(Assert.IsType<GelenOdemelerDrawer>(owner.Content).DataContext);
                    var detail = OpenDetail(payments.BankTransfers!);
                    Assert.False(openingDetails);
                    check(harness.Vm, payments, detail);
                }
                finally
                {
                    owner.Close(false);
                    WaitFor(opening);
                }
            });
            Assert.Null(error);
        }
    }

    private sealed record HeartbeatLicense(string CurrentLicenseKey) : ICurrentLicenseProvider;

    private static IEnumerable<T> VisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (var descendant in VisualDescendants<T>(child))
                yield return descendant;
        }
    }

    [Fact]
    public void OnayliDekont_CekmecedeGuncelSecimVeUyariBirlikteDegisir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var scope = TestBankStateSource.Observation();
            var customer = new BankCustomerRef(Guid.NewGuid().ToString("N"), "sentetik-dekont", "Instagram");
            var receipt = new BankReceiptDto(Guid.NewGuid(), "approved", 60m, At, customer);
            var requests = new BankRequestsDto(false, [], [receipt], []);
            var row = new BankTransferItem(Guid.NewGuid(), Revision, "awaiting", 60m, At,
                null, null, false, customer, null, null, [], [], requests, null, null, null, null, null, null,
                false, null, null, null);
            var pending = new TaskCompletionSource<BankApiResult<BankRequestsDto>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = 0;
            using var detail = new BankTransferDecisionViewModel(row, scope, () => scope, () => true,
                (_, _, _, _) => ++reads == 1
                    ? Task.FromResult(new BankApiResult<BankRequestsDto>(requests, 200, null)) : pending.Task,
                (_, _, _) => throw new InvalidOperationException());
            using var actions = new BankTransferDecisionActions(detail, () => true,
                (_, _, _, _) => throw new InvalidOperationException(), (_, _) => Task.CompletedTask);
            var drawer = new Drawer("Havale ayrıntısı");
            var view = BankTransferDecisionDrawer.Create(drawer, detail, actions);
            var window = WpfWait.OffScreenWindow(view, 560, 700);
            try
            {
                ThemeTestHost.Pump();
                var list = Assert.Single(VisualDescendants<ListBox>(view),
                    box => AutomationProperties.GetName(box) == "Aday dekontlar");
                var confirm = Assert.IsType<Button>(view.FindName("ConfirmButton"));
                var warning = Assert.Single(VisualDescendants<TextBlock>(view),
                    text => text.Text.Contains("iki ayrı ödeme", StringComparison.Ordinal));
                Assert.True(warning.IsVisible);
                Assert.True(confirm.IsEnabled);
                Assert.Contains(VisualDescendants<TextBlock>(list), text => text.Text == customer.Platform);
                list.SetCurrentValue(Selector.SelectedItemProperty, receipt);
                ThemeTestHost.Pump();
                Assert.Equal(2, reads);
                Assert.False(confirm.IsEnabled);
                pending.SetResult(new(requests, 200, null));
                Assert.True(WpfWait.Until(() => confirm.IsEnabled && Equals(confirm.Content, "Bu dekontun havalesi")));
                Assert.Equal(receipt, list.SelectedItem);
                Assert.False(warning.IsVisible);
                detail.SelectedReceipt = null;
                ThemeTestHost.Pump();
                Assert.True(warning.IsVisible);
                Assert.True(confirm.IsEnabled);
                Assert.Equal("Evet", confirm.Content);
            }
            finally
            {
                drawer.Close(false);
                window.Close();
            }
        });
        Assert.Null(error);
    }

    [Fact]
    public void Havale_ayrinti_cekmecesinde_bekleyen_onay_dugmeyi_kilitler()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var fixture = new Fixture();
            var response = new TaskCompletionSource<BankApiResult<BankDecisionResultDto>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Reply = ct => response.Task.WaitAsync(ct);
            var drawer = new Drawer("Havale ayrıntısı");
            var view = BankTransferDecisionDrawer.Create(drawer, fixture.Detail, fixture.Actions);
            try
            {
                view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, view));
                var size = new Size(560, 700);
                view.Measure(size);
                view.Arrange(new Rect(size));
                view.UpdateLayout();
                ThemeTestHost.Pump();
                var confirm = Assert.IsType<Button>(view.FindName("ConfirmButton"));
                Assert.True(confirm.IsEnabled);

                confirm.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, confirm));
                ThemeTestHost.Pump();
                Assert.True(fixture.Actions.IsBusy);
                Assert.False(confirm.IsEnabled);
                Assert.Empty(fixture.Refreshes);

                confirm.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, confirm));
                Assert.Equal(Operation.Confirm, Assert.Single(fixture.Writes).Action);

                response.SetResult(Ok("approved"));
                Assert.True(WpfWait.Until(() => !fixture.Actions.IsBusy));
                Assert.Equal(new Completion(fixture.Detail.OpenedItem.Id, "Havale onaylandı."),
                    Assert.Single(fixture.Refreshes));
                Assert.Single(fixture.Writes);
            }
            finally
            {
                drawer.Close(false);
            }
        });

        Assert.Null(error);
    }

    [Fact]
    public async Task Cift_tiklama_tek_karar_gonderir()
    {
        using var fixture = new Fixture();
        await fixture.Detail.InitializeAsync();
        fixture.Detail.SelectedReceipt = fixture.Receipt;
        var response = fixture.HoldWrite();

        var submitted = fixture.Actions.ConfirmAsync();
        Assert.True(fixture.Actions.IsBusy);
        Assert.False(fixture.Actions.CanInteract);
        await fixture.Actions.ConfirmAsync();
        await fixture.Actions.DeclineAsync();

        var sent = Assert.Single(fixture.Writes);
        Assert.Equal(Operation.Confirm, sent.Action);
        Assert.Equal(fixture.Detail.OpenedItem.Id, sent.TransferId);
        var request = Assert.IsType<BankConfirmRequest>(sent.Request);
        fixture.Detail.Requests[0].IsSelected = false;
        fixture.Detail.SelectedReceipt = null;

        Assert.Equal(fixture.CustomerId.ToString("N"), request.WpfCustomerId);
        Assert.Equal(Revision, request.DecisionRevision);
        Assert.True(request.RequestId is { } requestId && requestId != Guid.Empty);
        Assert.Equal(fixture.Receipt.PaymentId, request.ReceiptPaymentId);
        Assert.Equal("pending", request.ReceiptStatus);
        Assert.Equal(new BankConfirmRequestRow(fixture.Request.RecordId, fixture.Request.Version),
            Assert.Single(request.PaymentRequests!));

        response.SetResult(Ok("approved"));
        await submitted;
        await fixture.Actions.ConfirmAsync();

        Assert.False(fixture.Actions.IsBusy);
        Assert.False(fixture.Actions.CanInteract);
        Assert.Equal("Havale onaylandı.", fixture.Actions.ResultMessage);
        Assert.Equal(new Completion(sent.TransferId, "Havale onaylandı."), Assert.Single(fixture.Refreshes));
        Assert.Single(fixture.Writes);
    }

    [Theory]
    [InlineData(409, "stale", "Bilgi değişti, yenilendi")]
    [InlineData(409, "already-decided", "Başka yerde yanıtlandı")]
    [InlineData(409, "matching-stopped", "Banka bağlantısı durduruldu")]
    [InlineData(409, "questions-off", "Havale soruları kapalı")]
    [InlineData(409, "wpf-customer-purged", "Müşteri silinmiş; başka müşteri seçin")]
    [InlineData(409, "client-update-required", "Bu havale fazla ödeme içeriyor; uygulamayı güncelleyin ya da web panelinden onaylayın")]
    [InlineData(409, "revert-window", "Bu onayı hesap sahibi geri alabilir")]
    [InlineData(400, "invalid-request", "Havale kararı geçersiz. Listeyi yenileyin.")]
    [InlineData(401, null, "Oturum doğrulanamadı. Yeniden giriş yapın.")]
    [InlineData(403, null, "Havale kararı için yetkiniz yok.")]
    [InlineData(404, null, "Havale bulunamadı.")]
    [InlineData(200, "invalid-response", "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.")]
    [InlineData(503, null, "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.")]
    [InlineData(0, "network", "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.")]
    public async Task Bayat_cevap_otomatik_tekrar_gondermez(int status, string? code, string message)
    {
        using var fixture = new Fixture();
        fixture.Reply = _ => Task.FromResult(new BankApiResult<BankDecisionResultDto>(null, status, code));

        await fixture.Actions.DeclineAsync();
        await fixture.Actions.DeclineAsync();

        Assert.Single(fixture.Writes);
        Assert.Equal(message, fixture.Actions.ResultMessage);
        Assert.Equal(new Completion(null, message), Assert.Single(fixture.Refreshes));
        Assert.False(fixture.Actions.CanInteract);
    }

    [Theory]
    [InlineData("awaiting", nameof(Operation.Decline), "unmatched", "Öneri reddedildi.")]
    [InlineData("unmatched", nameof(Operation.Dismiss), "dismissed", "Havale kapatıldı.")]
    [InlineData("dismissed", nameof(Operation.Restore), "unmatched", "Havale geri açıldı.")]
    public async Task Gecerli_karar_satirin_revizyonunu_ve_istek_kimligini_tasir(
        string state, string operation, string nextState, string message)
    {
        using var fixture = new Fixture(state);
        fixture.Reply = _ => Task.FromResult(Ok(nextState));
        var actions = fixture.Actions;
        var action = Enum.Parse<Operation>(operation);
        Assert.Equal(state != "dismissed", actions.CanReview);
        Assert.Equal(state == "dismissed", actions.CanRestore);

        switch (action)
        {
            case Operation.Decline:
                await actions.DeclineAsync();
                break;
            case Operation.Dismiss:
                actions.DismissReason = "other";
                actions.DismissNote = new string('a', MaxDismissNoteLength);
                await actions.DismissAsync();
                break;
            case Operation.Restore:
                await actions.RestoreAsync();
                break;
        }

        var sent = Assert.Single(fixture.Writes);
        Assert.Equal(action, sent.Action);
        var (revision, requestId) = sent.Request switch
        {
            BankDismissRequest dismiss => (dismiss.DecisionRevision, dismiss.RequestId),
            BankDecisionRequest decision => (decision.DecisionRevision, decision.RequestId),
            _ => throw new InvalidOperationException()
        };
        Assert.Equal(Revision, revision);
        Assert.True(requestId is { } id && id != Guid.Empty);
        if (action == Operation.Dismiss)
        {
            var dismiss = Assert.IsType<BankDismissRequest>(sent.Request);
            Assert.Equal("other", dismiss.Reason);
            Assert.Equal(new string('a', MaxDismissNoteLength), dismiss.Note);
        }
        else Assert.IsType<BankDecisionRequest>(sent.Request);

        Assert.Equal(fixture.Detail.OpenedItem.Id, sent.TransferId);
        Assert.Equal(new Completion(sent.TransferId, message), Assert.Single(fixture.Refreshes));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("unsupported", 0)]
    [InlineData("own-transfer", 1)]
    [InlineData("other", MaxDismissNoteLength + 1)]
    public async Task Gecersiz_kapatma_gonderilmez(string? reason, int noteLength)
    {
        using var fixture = new Fixture("unmatched");
        fixture.Actions.DismissReason = reason;
        fixture.Actions.DismissNote = new string('a', noteLength);

        Assert.False(fixture.Actions.CanDismiss);
        await fixture.Actions.DismissAsync();

        Assert.Empty(fixture.Writes);
        Assert.Empty(fixture.Refreshes);
        Assert.True(fixture.Actions.CanInteract);
    }

    [Fact]
    public async Task Baska_gerekceye_gecince_onceki_not_gonderilmez()
    {
        using var fixture = new Fixture("unmatched");
        fixture.Reply = _ => Task.FromResult(Ok("dismissed"));
        fixture.Actions.DismissReason = "other";
        fixture.Actions.DismissNote = "fixture-note";
        fixture.Actions.DismissReason = "refund";

        await fixture.Actions.DismissAsync();

        var dismiss = Assert.IsType<BankDismissRequest>(Assert.Single(fixture.Writes).Request);
        Assert.Equal("refund", dismiss.Reason);
        Assert.Null(dismiss.Note);
    }

    [Fact]
    public async Task Canli_yazma_izni_yokken_gondermez()
    {
        using var fixture = new Fixture { CanWrite = false };
        await fixture.Detail.InitializeAsync();
        Assert.True(fixture.Detail.CanConfirm);
        Assert.False(fixture.Actions.CanInteract);
        await fixture.Actions.ConfirmAsync();
        await fixture.Actions.DeclineAsync();
        Assert.Empty(fixture.Writes);

        fixture.CanWrite = true;
        fixture.Actions.RefreshContext();
        Assert.True(fixture.Actions.CanConfirm);
    }

    [Theory]
    [InlineData("approved", false)]
    [InlineData("awaiting", true)]
    [InlineData("unmatched", false)]
    [InlineData("dismissed", false)]
    public async Task Satir_durumuna_uyumsuz_karar_gonderilmez(string state, bool deleted)
    {
        using var fixture = new Fixture(state, deleted);
        if (state != "dismissed") await fixture.Actions.RestoreAsync();
        await fixture.Actions.DeclineAsync();
        if (state != "unmatched")
        {
            fixture.Actions.DismissReason = "refund";
            await fixture.Actions.DismissAsync();
        }

        Assert.Empty(fixture.Writes);
        Assert.Empty(fixture.Refreshes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Kapanan_veya_oturumu_degisen_ayrintiya_gec_cevap_islenmez(bool close)
    {
        using var fixture = new Fixture();
        var response = fixture.HoldWrite();
        var submitted = fixture.Actions.DeclineAsync();
        var sent = Assert.Single(fixture.Writes);

        if (close) fixture.Actions.Dispose();
        else
        {
            fixture.CurrentScope = fixture.OpenedScope with { AuthGeneration = fixture.OpenedScope.AuthGeneration + 1 };
            fixture.Actions.RefreshContext();
        }
        Assert.True(sent.Token.IsCancellationRequested);

        response.SetResult(Ok("unmatched"));
        await submitted;

        Assert.Null(fixture.Actions.ResultMessage);
        Assert.Empty(fixture.Refreshes);
        Assert.False(fixture.Actions.IsBusy);
        Assert.False(fixture.Actions.CanInteract);
    }

    [Fact]
    public async Task Tasimanin_reddettigi_eski_oturum_icin_sonuc_gosterilmez()
    {
        using var fixture = new Fixture();
        fixture.Reply = _ => Task.FromResult(new BankApiResult<BankDecisionResultDto>(null, 0, "account-changed"));

        await fixture.Actions.DeclineAsync();

        Assert.Single(fixture.Writes);
        Assert.Null(fixture.Actions.ResultMessage);
        Assert.Empty(fixture.Refreshes);
    }

    [Fact]
    public async Task Ag_hatasi_ayni_kapsamda_sonucu_belirsiz_gosterir_ve_listeyi_okur()
    {
        using var fixture = new Fixture();
        var response = fixture.HoldWrite();
        var submitted = fixture.Actions.DeclineAsync();
        fixture.CanWrite = false;
        response.SetException(new HttpRequestException());

        await submitted;

        const string message = "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.";
        Assert.Equal(message, fixture.Actions.ResultMessage);
        Assert.Equal(new Completion(null, message), Assert.Single(fixture.Refreshes));
        Assert.Single(fixture.Writes);
    }

    private sealed record Write(Operation Action, Guid TransferId, object Request, CancellationToken Token);
    private sealed record Completion(Guid? RowId, string Message);

    private sealed class Fixture : IDisposable
    {
        public Guid CustomerId { get; } = Guid.NewGuid();
        public BankReceiptDto Receipt { get; } = new(Guid.NewGuid(), "pending", 60m, At, null);
        public BankRequestRowDto Request { get; } = new(Guid.NewGuid(), 8, $"session:{Guid.NewGuid():N}",
            "delivered", 80m, 75m, 60m, At, At, false, false, false, false, true);
        public BankStateObservation OpenedScope { get; } = new(Guid.NewGuid(), Guid.NewGuid(), 4, Guid.NewGuid(),
            new BankCountDto(true, false, true, 1, 0, At, 0, 0, false, WpfScopeVerified: true), true, At);
        public BankStateObservation? CurrentScope { get; set; }
        public bool CanWrite { get; set; } = true;
        public BankTransferDecisionViewModel Detail { get; }
        public BankTransferDecisionActions Actions { get; }
        public List<Write> Writes { get; } = [];
        public List<Completion> Refreshes { get; } = [];
        public Func<CancellationToken, Task<BankApiResult<BankDecisionResultDto>>> Reply { get; set; } =
            _ => throw new InvalidOperationException("Unexpected decision write");

        public Fixture(string state = "awaiting", bool deleted = false)
        {
            CurrentScope = OpenedScope;
            var requests = new BankRequestsDto(false, [Request], [Receipt], []);
            var item = new BankTransferItem(Guid.NewGuid(), Revision, state, 60m, At,
                IbanMasked: null, Description: null, DescriptionPurged: false,
                Proposal: new BankCustomerRef(CustomerId.ToString("N"), null, null), ManualCustomer: null, Layer: null,
                Candidates: [], AskReasons: [], Requests: requests, DismissReason: null, DecidedAt: null,
                ApprovalSource: null, ApprovedBy: null, PaymentId: null, Customer: null, TransactionDeleted: deleted,
                ShipmentState: null, ShipmentReason: null, ShipmentDifference: null);
            Detail = new BankTransferDecisionViewModel(item, OpenedScope, () => CurrentScope, () => true,
                (_, _, _, _) => Task.FromResult(new BankApiResult<BankRequestsDto>(requests, 200, null)),
                (_, _, _) => throw new InvalidOperationException("Unexpected customer search"));
            Actions = new BankTransferDecisionActions(Detail, () => CanWrite, (operation, id, request, ct) =>
            {
                Writes.Add(new(operation, id, request, ct));
                return Reply(ct);
            }, (id, message) =>
            {
                Refreshes.Add(new(id, message));
                return Task.CompletedTask;
            });
        }

        public TaskCompletionSource<BankApiResult<BankDecisionResultDto>> HoldWrite()
        {
            var source = new TaskCompletionSource<BankApiResult<BankDecisionResultDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
            Reply = _ => source.Task;
            return source;
        }

        public void Dispose()
        {
            Actions.Dispose();
            Detail.Dispose();
        }
    }

    private static BankApiResult<BankDecisionResultDto> Ok(string decision) => new(new(decision, Revision + 1), 200, null);
}
