using System.Globalization;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Pages;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using OrderDeck.App.Views.Shell;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Storage;
using OrderDeck.Tests.Sync;
using OrderDeck.Tests.TestHelpers;
using AppHost = OrderDeck.App.AppHost;
using WpfApp = OrderDeck.App.App;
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
                    button => AutomationProperties.GetName(button) == TransferName(item));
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
    [InlineData(2550, "25,50 ₺ fark, bakiyeye yazılmadı", false)]
    [InlineData(-125, "-1,25 ₺ fark, bakiyeye yazılmadı", false)]
    [InlineData(null, null, false)]
    [InlineData(null, null, true)]
    public void OnaylananlarSatiri_SunucuFarkiniVeOnayBilgisiniGosterir(int? kurus, string? expected, bool deleted)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            using var fixture = new Fixture("approved", deleted);
            var item = fixture.Detail.OpenedItem with
            {
                DecidedAt = At.AddHours(2), ApprovedBy = "staff", ApprovalSource = "bankhuman",
                ShipmentState = "bound", ShipmentDifference = kurus / 100m
            };
            var vm = new BankTransfersViewModel(() => fixture.CurrentScope, (_, lane, _, _) =>
                Task.FromResult(new BankApiResult<BankTransferPage>(
                    new BankTransferPage(lane == "approved" ? [item] : [], null), 200, null)));
            vm.ActivateAsync().GetAwaiter().GetResult();
            vm.SelectLaneAsync(BankTransferLane.Approved).GetAwaiter().GetResult();
            var view = new BankTransfersView { DataContext = vm };
            var window = WpfWait.OffScreenWindow(view, width: 400, height: 700);
            try
            {
                ThemeTestHost.Pump();
                var row = Assert.Single(VisualDescendants<Button>(view),
                    button => AutomationProperties.GetName(button) == TransferName(item));
                var texts = VisualDescendants<TextBlock>(row).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
                var tr = CultureInfo.GetCultureInfo("tr-TR");
                if (deleted)
                {
                    Assert.Contains(texts, t => t.Contains("Banka hareketi silindi"));
                    Assert.Contains(texts, t => t.Contains("Ödeme zamanı · " + At.LocalDateTime.ToString("g", tr)));
                    Assert.DoesNotContain(texts, t => t.Contains("Hareket zamanı"));
                }
                else
                {
                    Assert.Contains(texts, t => t.Contains("Hareket zamanı · " + At.LocalDateTime.ToString("g", tr)));
                    Assert.DoesNotContain(texts, t => t.Contains("Banka hareketi silindi") || t.Contains("Ödeme zamanı"));
                }
                Assert.Contains(texts, t => t.Contains("Onay zamanı · " + At.AddHours(2).LocalDateTime.ToString("g", tr)));
                Assert.Contains(texts, t => t.Contains("Personel"));
                Assert.Contains(texts, t => t.Contains("Banka onayı"));
                Assert.Contains("Kargo adımı tamamlandı", texts);
                if (expected is null)
                    Assert.DoesNotContain(texts, t => t.Contains("fark"));
                else
                    Assert.Contains(expected, texts);
            }
            finally { window.Close(); }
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
                gelenOdemelerFactory: manual => new GelenOdemelerViewModel(manual, () => source.GetBankObservation(), api));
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
    [InlineData(false, "bayat")]
    [InlineData(true, "bayat")]
    [InlineData(false, "lisans")]
    [InlineData(false, "kip")]
    [InlineData(false, "kopya")]
    [InlineData(false, "hesap")]
    public void BS11_01_Kapali_ayrintida_yenileme_sirasinda_kapsam_degisirse_tekrar_gitmez(bool approved, string change)
    {
        using var fixture = new Fixture(approved ? "approved" : "awaiting");
        var screen = new DecisionScreen(fixture.Detail.OpenedItem);
        var unauthorized = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        screen.RefreshSession = () =>
        {
            refreshing.SetResult();
            return resume.Task;
        };
        var posts = 0;
        screen.RespondAsync = _ => ++posts == 1 ? unauthorized.Task : Task.FromResult(FakeHttpMessageHandler.Empty(403));
        screen.Run((shell, payments, _) =>
        {
            var revert = screen.RevertActions();
            if (approved) revert.SelectedReasonCode = "other";
            var sent = approved ? revert.RevertAsync() : screen.DecisionActions().DeclineAsync();
            Assert.Equal(1, posts);
            Assert.True(screen.Stack.CloseTop());
            WaitFor(screen.Opening!);
            unauthorized.SetResult(FakeHttpMessageHandler.Empty(401));
            WaitFor(refreshing.Task);
            var scope = screen.CurrentBankState;
            screen.Publish(change switch
            {
                "bayat" => scope with { IsStale = true },
                "lisans" => scope with { LicenseGeneration = scope.LicenseGeneration + 1 },
                "kip" => scope with { SalesMode = (1, DateTimeOffset.UtcNow) },
                "kopya" => scope with { ReplicaId = Guid.NewGuid() },
                _ => scope with { AccountId = Guid.NewGuid() },
            });
            resume.SetResult();
            WaitFor(sent);

            Assert.Equal(1, posts);
            if (change == "bayat") Assert.Contains("gönderilmedi", payments.BankTransfers!.DecisionNotice);
            else Assert.Null(payments.BankTransfers!.DecisionNotice);
            Assert.Null(shell.SalesPushWarning);
        }, licensed: false, selectApproved: approved);
    }

    [Fact]
    public void BS11_02_Ikinci_havale_acikken_ilk_havalenin_belirsiz_sonucu_seritte_kalir()
    {
        using var fixture = new Fixture();
        var screen = new DecisionScreen(fixture.Detail.OpenedItem);
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = 0;
        screen.RespondAsync = request => request.Method == HttpMethod.Get
            ? Task.FromResult(FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(screen.Item.Requests)))
            : ++posts == 1 ? reply.Task : Task.FromResult(FakeHttpMessageHandler.Empty(403));
        screen.Run((shell, payments, first) =>
        {
            var list = payments.BankTransfers!;
            var sent = screen.DecisionActions().DeclineAsync();
            Assert.True(screen.Stack.CloseTop());
            WaitFor(screen.Opening!);
            screen.Item = screen.Item with { Id = Guid.NewGuid() };
            WaitFor(list.RefreshAsync());
            var second = screen.OpenDetail(list);
            Assert.NotEqual(first.OpenedItem.Id, second.OpenedItem.Id);
            var reads = screen.PageReads;
            reply.SetException(new HttpRequestException());
            WaitFor(sent);
            Assert.Equal(reads + 1, screen.PageReads);
            WaitFor(screen.DecisionActions().DeclineAsync());
            Assert.Equal(2, posts);
            Assert.Equal("Havale kararı için yetkiniz yok.", list.DecisionNotice);
            Assert.Equal("İşlemin sonucu doğrulanamadı. Listeyi yenileyin.", shell.SalesPushWarning);
            Assert.True(screen.Stack.CloseTop());
            WaitFor(screen.Opening!);
        }, licensed: false);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void BS11_03_Sorular_kapandiktan_sonra_baslayan_geri_alma_sonucu_listeye_ulasir(bool stopped, bool close)
    {
        using var fixture = new Fixture("approved");
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var screen = new DecisionScreen(fixture.Detail.OpenedItem) { RespondAsync = _ => reply.Task };
        screen.Run((shell, payments, _) =>
        {
            var list = payments.BankTransfers!;
            Assert.Equal(BankTransferLane.Approved, list.Lane);
            var before = screen.CurrentBankState;
            screen.Publish(before with { Bank = before.Bank! with { Enabled = false, Stopped = stopped, Revertable = true } });
            Assert.True(WpfWait.Until(() => !list.IsLoading));
            var revert = screen.RevertActions();
            revert.SelectedReasonCode = "other";
            Assert.True(revert.CanRevert);
            var reads = screen.PageReads;
            var sent = revert.RevertAsync();
            Assert.True(screen.PostToken.CanBeCanceled);
            if (close)
            {
                Assert.True(screen.Stack.CloseTop());
                WaitFor(screen.Opening!);
            }
            var cancelled = screen.PostToken.IsCancellationRequested;
            reply.SetResult(FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(
                new BankRevertResultDto("unmatched", Revision + 1, "rejected", false, false, false))));
            WaitFor(sent);
            Assert.False(cancelled);
            Assert.Equal(reads + 1, screen.PageReads);
            Assert.Equal("Havale onayı geri alındı.", list.DecisionNotice);
            Assert.Null(shell.SalesPushWarning);
            if (!close)
            {
                Assert.Equal(list.DecisionNotice, revert.ResultMessage);
                Assert.True(screen.Stack.CloseTop());
                WaitFor(screen.Opening!);
            }
        }, licensed: false, selectApproved: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BS11_04_Ayni_havale_yeniden_acilinca_ikinci_yazim_ilk_yanitla_serbest_kalir(bool approved)
    {
        using var fixture = new Fixture(approved ? "approved" : "awaiting");
        var screen = new DecisionScreen(fixture.Detail.OpenedItem);
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = 0;
        screen.RespondAsync = request => request.Method == HttpMethod.Get
            ? Task.FromResult(FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(screen.Item.Requests)))
            : ++posts == 1 ? reply.Task : Task.FromResult(FakeHttpMessageHandler.Empty(403));
        screen.Run((_, payments, _) =>
        {
            Task Send()
            {
                if (!approved) return screen.DecisionActions().DeclineAsync();
                var revert = screen.RevertActions();
                revert.SelectedReasonCode = "other";
                return revert.RevertAsync();
            }

            var sent = Send();
            Assert.True(screen.Stack.CloseTop());
            WaitFor(screen.Opening!);
            screen.OpenDetail(payments.BankTransfers!);
            WaitFor(Send());
            var concurrent = posts;
            reply.SetResult(FakeHttpMessageHandler.Empty(403));
            WaitFor(sent);
            Assert.Equal(1, concurrent);
            WaitFor(Send());
            Assert.Equal(2, posts);
            Assert.True(screen.Stack.CloseTop());
            WaitFor(screen.Opening!);
        }, licensed: false, selectApproved: approved);
    }

    [Fact]
    public async Task BS11_06_Gizlenen_sekme_aciklamasi_satis_gozleminin_yeni_iznine_baglanir()
    {
        using var fixture = new Fixture();
        var screen = new DecisionScreen(fixture.Detail.OpenedItem);
        using var db = new InMemorySqlite();
        using var sales = new FakeSalesServer { Bank = screen.CurrentBankState.Bank };
        using var http = new HttpClient(sales, disposeHandler: false) { BaseAddress = new Uri("https://example.invalid") };
        var source = await StartSalesSourceAsync(db, sales, http);
        screen.Respond = _ => FakeHttpMessageHandler.Problem(409, "questions-off");
        screen.Run((shell, payments, vm) =>
        {
            sales.Bank = sales.Bank! with { Enabled = false, Revertable = false, Awaiting = 0 };
            vm.SearchText = "aday";
            WaitFor(vm.SearchCustomersAsync());
            WaitFor(screen.Opening!);
            Assert.False(payments.HasBankTransfers);
            WaitFor(source.RefreshAsync());
            ThemeTestHost.Pump();
            Assert.Equal("Havale soruları kapalı", shell.SalesPushWarning);
        }, source, licensed: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BS1_Basarisiz_tur_acik_havaleyi_ve_secimi_korur_yazimi_bekletir(bool approved)
    {
        using var fixture = new Fixture(approved ? "approved" : "awaiting");
        var screen = new DecisionScreen(fixture.Detail.OpenedItem);
        using var db = new InMemorySqlite();
        using var sales = new FakeSalesServer
        {
            Bank = screen.CurrentBankState.Bank! with { Enabled = !approved, Revertable = approved },
        };
        using var http = new HttpClient(sales, disposeHandler: false) { BaseAddress = new Uri("https://example.invalid") };
        var source = await StartSalesSourceAsync(db, sales, http);
        var posts = 0;
        screen.Respond = request =>
        {
            if (request.Method == HttpMethod.Get)
                return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(screen.Item.Requests));
            posts++;
            return FakeHttpMessageHandler.Empty(503);
        };
        screen.Run((_, payments, detail) =>
        {
            var drawer = screen.Stack.Top;
            var list = payments.BankTransfers!;
            var lane = approved ? BankTransferLane.Approved : BankTransferLane.Awaiting;
            var row = Assert.Single(list.Rows);
            var actions = screen.DecisionActions();
            var revert = screen.RevertActions();
            if (approved) revert.SelectedReasonCode = "other";
            else Assert.Single(detail.Requests).IsSelected = true;
            Assert.True(approved ? revert.CanRevert : actions.CanConfirm);

            sales.EnqueueStatus(FakeSalesServer.State, 503);
            WaitFor(source.RefreshAsync());
            Assert.Null(source.CurrentBankState);
            Assert.True(WpfWait.Until(() => payments.BankState is { IsStale: true }));
            Assert.False(approved ? revert.CanRevert : actions.CanConfirm);
            WaitFor(approved ? revert.RevertAsync() : actions.ConfirmAsync());
            Assert.Equal(0, posts);
            Assert.True(payments.IsHavalelerActive);
            Assert.True(detail.IsCurrent);
            Assert.Same(drawer, screen.Stack.Top);
            Assert.Same(row, Assert.Single(list.Rows));
            Assert.Equal(lane, list.Lane);

            WaitFor(source.RefreshAsync());
            Assert.True(WpfWait.Until(() => payments.BankState is { IsStale: false } && !list.IsLoading
                && screen.PageReads == 2 && (approved ? revert.CanRevert : actions.CanConfirm)));
            Assert.Same(drawer, screen.Stack.Top);
            Assert.Equal(lane, list.Lane);
            if (approved) Assert.Equal("other", revert.SelectedReasonCode);
            else Assert.True(Assert.Single(detail.Requests).IsSelected);
            Assert.True(screen.Stack.CloseTop());
            WaitFor(screen.Opening!);
        }, source, licensed: false);
    }

    [Theory]
    [InlineData(false, 200, "Öneri reddedildi.")]
    [InlineData(false, 403, "Havale kararı için yetkiniz yok.")]
    [InlineData(false, 503, "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.")]
    [InlineData(true, 200, "Havale onayı geri alındı.")]
    [InlineData(true, 403, "Geri alma işlemi için yetkiniz yok.")]
    [InlineData(true, 503, "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.")]
    public void BS1_Karardan_sonra_cekmece_kapansa_da_yanit_listeye_ulasir(bool approved, int status, string message)
    {
        using var fixture = new Fixture(approved ? "approved" : "awaiting");
        var screen = new DecisionScreen(fixture.Detail.OpenedItem);
        if (approved) screen.Publish(screen.CurrentBankState with
        {
            Bank = screen.CurrentBankState.Bank! with { Enabled = false, Revertable = true },
        });
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        screen.RespondAsync = _ => reply.Task;
        screen.Run((shell, payments, _) =>
        {
            var actions = screen.DecisionActions();
            var revert = screen.RevertActions();
            if (approved) revert.SelectedReasonCode = "other";
            var sent = approved ? revert.RevertAsync() : actions.DeclineAsync();
            Assert.True(WpfWait.Until(() => screen.PostToken.CanBeCanceled));
            var reads = screen.PageReads;
            Assert.True(screen.Stack.CloseTop());
            WaitFor(screen.Opening!);
            var cancelled = screen.PostToken.IsCancellationRequested;
            reply.SetResult(status != 200 ? FakeHttpMessageHandler.Empty(status)
                : FakeHttpMessageHandler.Json(200, approved
                    ? JsonSerializer.Serialize(new BankRevertResultDto("unmatched", Revision + 1, "rejected", false, false, false))
                    : JsonSerializer.Serialize(new BankDecisionResultDto("unmatched", Revision + 1))));
            WaitFor(sent);

            Assert.False(cancelled);
            Assert.Null(actions.ResultMessage);
            Assert.Null(revert.ResultMessage);
            Assert.Equal(message, payments.BankTransfers!.DecisionNotice);
            Assert.Null(shell.SalesPushWarning);
            Assert.Equal(reads + 1, screen.PageReads);
        }, licensed: false);
    }

    [Fact]
    public async Task BS1_Gonderim_sirasinda_503_ve_kapanis_belirsiz_sonucu_kaybettirmez()
    {
        using var fixture = new Fixture();
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var screen = new DecisionScreen(fixture.Detail.OpenedItem) { RespondAsync = _ => reply.Task };
        using var db = new InMemorySqlite();
        using var sales = new FakeSalesServer { Bank = screen.CurrentBankState.Bank };
        using var http = new HttpClient(sales, disposeHandler: false) { BaseAddress = new Uri("https://example.invalid") };
        var source = await StartSalesSourceAsync(db, sales, http);
        screen.Run((shell, payments, detail) =>
        {
            var sent = screen.DecisionActions().DeclineAsync();
            Assert.True(WpfWait.Until(() => screen.PostToken.CanBeCanceled));
            sales.EnqueueStatus(FakeSalesServer.State, 503);
            WaitFor(source.RefreshAsync());
            Assert.True(WpfWait.Until(() => payments.BankState is { IsStale: true }));
            Assert.True(detail.IsCurrent);
            Assert.True(screen.Stack.CloseTop());
            WaitFor(screen.Opening!);
            Assert.False(screen.PostToken.IsCancellationRequested);

            reply.SetException(new HttpRequestException());
            WaitFor(sent);
            Assert.Equal("İşlemin sonucu doğrulanamadı. Listeyi yenileyin.", payments.BankTransfers!.DecisionNotice);
            Assert.True(WpfWait.Until(() => payments.BankState is { IsStale: false } && screen.PageReads == 2));
            Assert.Null(shell.SalesPushWarning);
        }, source, licensed: false);
    }

    [Theory]
    [InlineData("aynı")]
    [InlineData("hesap")]
    [InlineData("lisans")]
    [InlineData("kip")]
    [InlineData("banka")]
    public void BS1_Liste_de_kapaninca_sonuc_yalniz_ayni_kapsamin_seridine_ulasir(string change)
    {
        using var fixture = new Fixture();
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var screen = new DecisionScreen(fixture.Detail.OpenedItem) { RespondAsync = _ => reply.Task };
        screen.Run((shell, payments, _) =>
        {
            var sent = screen.DecisionActions().DeclineAsync();
            Assert.True(WpfWait.Until(() => screen.PostToken.CanBeCanceled));
            Assert.True(screen.Stack.CloseTop());
            WaitFor(screen.Opening!);
            Assert.True(screen.Stack.CloseTop());
            var before = screen.CurrentBankState;
            screen.Publish(change switch
            {
                "hesap" => before with { AuthGeneration = before.AuthGeneration + 1 },
                "lisans" => before with { LicenseGeneration = before.LicenseGeneration + 1 },
                "kip" => before with { SalesMode = (1, DateTimeOffset.UtcNow) },
                "banka" => before with { Bank = before.Bank! with { Enabled = false } },
                _ => before with { IsStale = true },
            });
            reply.SetException(new HttpRequestException());
            WaitFor(sent);
            Assert.Null(payments.BankTransfers!.DecisionNotice);
            Assert.Equal(change == "aynı" ? "İşlemin sonucu doğrulanamadı. Listeyi yenileyin." : null,
                shell.SalesPushWarning);
        }, licensed: false);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task GeriAlma_SatisTuruDusunce_UyariyiYalnizAyniHesabaBirKezTasir(
        bool stateFails, bool accountChanged)
    {
        using var fixture = new Fixture("approved");
        var screen = new DecisionScreen(fixture.Detail.OpenedItem);
        var posts = 0;
        screen.Respond = request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith($"/{screen.Item.Id:D}/revert", request.RequestUri!.AbsolutePath);
            posts++;
            screen.Item = screen.Item with { Decision = "unmatched", DecisionRevision = Revision + 1 };
            return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(
                new BankRevertResultDto("unmatched", Revision + 1, "rejected", false, false, true)));
        };

        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var account = TestBankStateSource.Observation();
        using var sales = new FakeSalesServer
        {
            Bank = account.Bank! with { Enabled = false, Revertable = true, Awaiting = 0, Unmatched = 0, ShippingPending = 0 }
        };
        using var transport = new HttpMessageInvoker(sales, disposeHandler: false);
        var reads = 0;
        using var http = new HttpClient(new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/sales/state", StringComparison.Ordinal)
                && Interlocked.Increment(ref reads) == 2 && stateFails)
            {
                if (accountChanged)
                    account = account with { AccountId = Guid.NewGuid(), AuthGeneration = account.AuthGeneration + 1 };
                return Task.FromResult(FakeHttpMessageHandler.Empty(503));
            }
            return transport.SendAsync(request, CancellationToken.None);
        })) { BaseAddress = new Uri("https://example.invalid") };
        var license = new HeartbeatLicense(sales.Lisans);
        var settings = new AppSettings();
        var state = new SalesSyncStateService(new LicenseApiClient(http, new LicenseTokenStore()),
            TestSalesEnvelope.For(db, license), new ReplicaIdentityRepository(db), new SalesSyncStateRepository(db),
            license, () => settings, NullLogger<SalesSyncStateService>.Instance,
            () => (account.AccountId, account.AuthGeneration));
        Assert.Equal(SalesStateTourOutcome.Ok, await state.TourOnceAsync(CancellationToken.None));
        var source = new SalesSyncBankStateSource(state);
        var scope = Assert.IsType<BankStateObservation>(source.CurrentBankState);
        const string message = "Havale onayı geri alındı. · Alıcı ödemeli işaretini müşteri kartından kaldırın.";
        screen.Run((shell, payments, _) =>
        {
            var notifications = new List<string>();
            shell.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(shell.SalesPushWarning) && shell.SalesPushWarning is { } notice)
                    notifications.Add(notice);
            };
            var actions = screen.RevertActions();
            actions.SelectedReasonCode = "wrong-customer";
            WaitFor(actions.RevertAsync());
            Assert.Equal(1, posts);
            Assert.Equal(2, Volatile.Read(ref reads));
            Assert.Equal(message, actions.ResultMessage);
            if (stateFails) Assert.Null(source.CurrentBankState);
            if (accountChanged)
            {
                Assert.Null(payments.BankTransfers!.DecisionNotice);
                Assert.Null(source.GetBankObservation());
            }
            else
            {
                Assert.True(payments.IsHavalelerActive);
                Assert.Equal(message, payments.BankTransfers!.DecisionNotice);
                Assert.Equal(stateFails, payments.BankState!.IsStale);
                Assert.False(screen.Opening!.IsCompleted);
                Assert.True(screen.Stack.CloseTop());
            }
            WaitFor(screen.Opening!);
            Assert.Single(screen.Stack.Items);
            Assert.Equal(!accountChanged, payments.HasBankTransfers);
            Assert.Equal(!accountChanged, source.IsBankPostIdentityCurrent(scope));
            if (stateFails && !accountChanged)
            {
                WaitFor(source.RefreshAsync());
                Assert.True(WpfWait.Until(() => payments.BankState is { IsStale: false }));
                Assert.True(payments.IsHavalelerActive);
                Assert.Equal(message, payments.BankTransfers!.DecisionNotice);
            }
            Assert.Empty(notifications);
            Assert.Null(shell.SalesPushWarning);
        }, source);
    }

    [Fact]
    public async Task GeriAlma_BelirsizPostVeBasarisizSatisTuru_UsttekiBagimsizCekmeceleriKapatmaz()
    {
        using var fixture = new Fixture("approved");
        var item = fixture.Detail.OpenedItem;
        var screen = new DecisionScreen(item with { Customer = item.Proposal });
        using var db = new InMemorySqlite();
        using var sales = new FakeSalesServer
        {
            Bank = screen.CurrentBankState.Bank! with { Enabled = false, Revertable = true, Awaiting = 0, ShippingPending = 0 }
        };
        using var http = new HttpClient(sales, disposeHandler: false) { BaseAddress = new Uri("https://example.invalid") };
        var source = await StartSalesSourceAsync(db, sales, http);
        sales.EnqueueStatus(FakeSalesServer.State, 503);
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = 0;
        screen.RespondAsync = request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith($"/{item.Id:D}/revert", request.RequestUri!.AbsolutePath);
            Interlocked.Increment(ref posts);
            return reply.Task;
        };

        screen.Run((shell, payments, detail) =>
        {
            var stack = screen.Stack;
            var owner = stack.Items[0];
            var bank = stack.Top!;
            var notices = new List<string>();
            shell.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(shell.SalesPushWarning) && shell.SalesPushWarning is { } notice)
                    notices.Add(notice);
            };
            Assert.True(detail.CanOpenLocalCustomer);
            var actions = screen.RevertActions();
            actions.SelectedReasonCode = "wrong-customer";
            var pending = actions.RevertAsync();
            Assert.True(WpfWait.Until(() => Volatile.Read(ref posts) == 1));
            Assert.False(pending.IsCompleted);

            var search = stack.ShowAsync("Müşteriler", _ => new Grid());
            var searchDrawer = stack.Top;
            var note = new TextBox();
            var edit = stack.ShowAsync("Müşteri Detayı", _ => note);
            var editor = stack.Top;
            note.Text = "Kaydedilmemiş not";
            reply.SetException(new HttpRequestException());
            WaitFor(pending);

            Assert.Null(source.CurrentBankState);
            Assert.True(payments.IsHavalelerActive);
            Assert.True(detail.CanOpenLocalCustomer);
            Assert.True(actions.IsCurrent);
            Assert.False(actions.CanRevert);
            Assert.False(bank.Completion.IsCompleted);
            Assert.Contains(bank, stack.Items);
            Assert.False(search.IsCompleted);
            Assert.False(edit.IsCompleted);
            Assert.Same(editor, stack.Top);
            Assert.Equal("Kaydedilmemiş not", Assert.IsType<TextBox>(stack.Top!.Content).Text);
            const string message = "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.";
            Assert.Equal(message, actions.ResultMessage);
            Assert.True(stack.CloseTop());
            Assert.Same(searchDrawer, stack.Top);
            Assert.True(stack.CloseTop());
            Assert.Same(bank, stack.Top);
            Assert.True(stack.CloseTop());
            WaitFor(screen.Opening!);
            Assert.Same(owner, Assert.Single(stack.Items));
            ThemeTestHost.Pump();
            Assert.Equal(message, payments.BankTransfers!.DecisionNotice);
            Assert.Empty(notices);
            Assert.Null(shell.SalesPushWarning);
            Assert.Equal(1, posts);
        }, source);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void HavaleKapsamiGecersizlesince_BagliKartVeBakiyeSonlanir_BagimsizKartinNotuKorunur(
        bool accountChanged, bool covered)
    {
        using var fixture = new Fixture("approved");
        var item = fixture.Detail.OpenedItem;
        var screen = new DecisionScreen(item with { Customer = item.Proposal });
        var scope = screen.CurrentBankState with
        {
            Bank = screen.CurrentBankState.Bank! with { Enabled = false, Revertable = true, Awaiting = 0 }
        };
        var source = new TestBankStateSource { CurrentBankState = scope };
        screen.Run((shell, _, detail) =>
        {
            var h = screen.Harness;
            var stack = screen.Stack;
            var id = fixture.CustomerId.ToString("N");
            h.CustomerRepo.Insert(new Customer(id, "tiktok", "sentetik_musteri", null, null,
                1000, 1000, false, null, null, 0, 0m, null, null, null));
            var labels = new LabelRepository(h.Db);
            var sessions = new SessionRepository(h.Db);
            var handler = new FakeHttpMessageHandler(request => request.Method == HttpMethod.Get
                ? FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new CustomerBalanceDetailsResponse(
                    new CustomerBalanceDto(fixture.CustomerId, scope.LicenseId, 0m, At), [])))
                : FakeHttpMessageHandler.Empty(204));
            using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid") };
            var api = new LicenseApiClient(http, new LicenseTokenStore());
            using var services = new ServiceCollection()
                .AddSingleton<IDrawerService>(stack)
                .AddTransient(_ => new CustomerDetailViewModel(h.CustomerRepo, labels, h.Labels,
                    new GiveawayRepository(h.Db), h.Sessions, api, stack))
                .AddTransient(_ => new CustomerSearchViewModel(h.CustomerRepo,
                    new CustomerService(h.CustomerRepo, sessions, labels, h.Clock.Object),
                    sessions, labels, paymentService: null!, dialogService: h.Dialogs))
                .BuildServiceProvider();
            var host = (AppHost)RuntimeHelpers.GetUninitializedObject(typeof(AppHost));
            typeof(AppHost).GetField("<Services>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(host, services);
            var hostProperty = typeof(WpfApp).GetProperty(nameof(WpfApp.Host))!;
            var previousHost = WpfApp.Host;
            try
            {
                hostProperty.SetValue(null, host);
                var owner = stack.Items[0];
                var bank = stack.Top!;
                Assert.True(detail.CanOpenLocalCustomer);
                detail.OpenLocalCustomer();
                var card = stack.Top!;
                var customer = Assert.IsType<CustomerDetailViewModel>(
                    Assert.IsType<CustomerDetailDrawer>(card.Content).DataContext);
                Assert.True(WpfWait.Until(() => customer.BalanceLoaded));
                var adding = customer.AddBalanceCommand.ExecuteAsync(null);
                var balance = stack.Top!;
                var form = Assert.IsType<AddBalanceDrawer>(balance.Content);
                Assert.IsType<TextBox>(form.FindName("TbAmount")).Text = "25";
                Assert.True(Assert.IsType<Button>(form.FindName("BtnSave")).IsEnabled);
                var chain = new[] { balance, card, bank };
                var closed = new List<Drawer>();
                foreach (var drawer in chain) drawer.Closed += closed.Add;

                // Aynı müşterinin menüden açılan ikinci kartı havale zincirine ait değil.
                Task? searching = null;
                Drawer? search = null;
                Drawer? independent = null;
                if (covered)
                {
                    searching = shell.OpenCustomerSearchCommand.ExecuteAsync(null);
                    search = stack.Top!;
                    var view = Assert.IsType<CustomerSearchDrawer>(search.Content);
                    var list = Assert.IsType<ListBox>(view.FindName("ResultsList"));
                    Assert.True(WpfWait.Until(() => list.Items.Count == 1));
                    list.SelectedIndex = 0;
                    list.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    {
                        RoutedEvent = Control.MouseDoubleClickEvent
                    });
                    independent = stack.Top!;
                    var editor = Assert.IsType<CustomerDetailViewModel>(
                        Assert.IsType<CustomerDetailDrawer>(independent.Content).DataContext);
                    Assert.NotSame(customer, editor);
                    editor.NotesEdit = "Kaydedilmemiş not";
                }

                source.Publish(accountChanged
                    ? scope with { AccountId = Guid.NewGuid(), AuthGeneration = scope.AuthGeneration + 1 }
                    : null);
                WaitFor(screen.Opening!);
                Assert.False(detail.IsCurrent);
                if (covered)
                {
                    Assert.Empty(closed);
                    Assert.Same(independent, stack.Top);
                    Assert.False(independent!.Completion.IsCompleted);
                    Assert.False(searching!.IsCompleted);
                    var editor = Assert.IsType<CustomerDetailViewModel>(
                        Assert.IsType<CustomerDetailDrawer>(independent.Content).DataContext);
                    Assert.Equal("Kaydedilmemiş not", editor.NotesEdit);
                    Assert.Null(h.CustomerRepo.GetById(id)!.Notes);
                    Assert.True(balance.Completion.IsCompletedSuccessfully);
                    Assert.True(card.Completion.IsCompletedSuccessfully);
                    Assert.True(stack.CloseTop());
                    Assert.Same(search, stack.Top);
                    Assert.True(stack.CloseTop());
                    WaitFor(searching);
                }

                // Eski form yeniden öne çıkarsa operatör Kaydet'e basabilir.
                if (stack.Top?.Content is AddBalanceDrawer visible)
                    Assert.IsType<Button>(visible.FindName("BtnSave")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                ThemeTestHost.Pump();
                Assert.DoesNotContain(handler.Requests, request => request.Method == HttpMethod.Post);
                Assert.Same(owner, Assert.Single(stack.Items));
                if (!covered) Assert.Equal(chain, closed);
                foreach (var drawer in chain)
                {
                    Assert.True(drawer.Completion.IsCompletedSuccessfully);
                    Assert.False(drawer.Completion.GetAwaiter().GetResult());
                }
                WaitFor(adding);
            }
            finally { hostProperty.SetValue(null, previousHost); }
        }, source);
    }

    private static async Task<SalesSyncBankStateSource> StartSalesSourceAsync(
        InMemorySqlite db, FakeSalesServer sales, HttpClient http)
    {
        new MigrationRunner(db).Run();
        var account = TestBankStateSource.Observation();
        var license = new HeartbeatLicense(sales.Lisans);
        var settings = new AppSettings();
        var state = new SalesSyncStateService(new LicenseApiClient(http, new LicenseTokenStore()),
            TestSalesEnvelope.For(db, license), new ReplicaIdentityRepository(db), new SalesSyncStateRepository(db),
            license, () => settings, NullLogger<SalesSyncStateService>.Instance,
            () => (account.AccountId, account.AuthGeneration));
        Assert.Equal(SalesStateTourOutcome.Ok, await state.TourOnceAsync(CancellationToken.None));
        return new SalesSyncBankStateSource(state);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void GeriAlma_SifirdanIlkShortageOlusunca_KartiHemenAcar(bool allocation, bool success) =>
        CheckReversalShipping(allocation, success ? 200 : 409, expectRefresh: success);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GeriAlma_SifirSayacOlayiGecikince_EskiKartiYeniSoruylaDegistirir(bool allocation) =>
        CheckReversalShipping(allocation, 200, expectRefresh: true, delayedCount: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task GeriAlma_OncekiSatisTurununSifirYanitiGecikince_YeniShortageKartiniKorur(
        bool allocation, bool lostReply)
    {
        using var fixture = new Fixture(allocation ? "awaiting" : "approved");
        var part = new BankAllocationRowDto(Guid.NewGuid(), fixture.Request.RecordId, "payment", 40m);
        var item = fixture.Detail.OpenedItem with { Requests = new(false, [fixture.Request], [], [part]) };
        var screen = new DecisionScreen(item);
        var counts = screen.CurrentBankState.Bank! with
        {
            Enabled = allocation, Revertable = true, Awaiting = allocation ? 1 : 0, ShippingPending = 1
        };
        using var db = new InMemorySqlite();
        using var sales = new FakeSalesServer { Bank = counts };
        using var transport = new HttpMessageInvoker(sales, disposeHandler: false);
        var zeroReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliverZero = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        using var http = new HttpClient(new FakeHttpMessageHandler(async request =>
        {
            var response = await transport.SendAsync(request, CancellationToken.None).ConfigureAwait(false);
            if (request.RequestUri!.AbsolutePath.EndsWith("/sales/state", StringComparison.Ordinal)
                && Interlocked.Increment(ref reads) == 2)
            {
                // Sunucu sıfır sayacını yanıta yazdı. İstemciye ancak geri alma sonuçlanınca ulaşacak.
                zeroReady.SetResult();
                await deliverZero.Task.ConfigureAwait(false);
            }
            return response;
        })) { BaseAddress = new Uri("https://example.invalid") };
        var source = await StartSalesSourceAsync(db, sales, http);
        var oldStep = new ShippingStepItemDto(Guid.NewGuid(), 3, "needsdecision", "shortage", null,
            Guid.NewGuid(), 80m, item.Proposal!, null, 1, false, false, ["normal", "hold"], 40m, null, At);
        var newStep = oldStep with { Id = Guid.NewGuid(), PaymentId = Guid.NewGuid() };
        var posts = 0;
        screen.Respond = request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/api/panel/bank-transfers/shipping-steps?state=pending", request.RequestUri!.PathAndQuery);
                var page = new ShippingStepListDto([posts == 0 ? oldStep : newStep]);
                return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(page));
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(allocation ? $"/api/panel/payment-expectations/allocations/{part.Id:D}/reverse"
                : $"/api/panel/bank-transfers/{item.Id:D}/revert", request.RequestUri!.AbsolutePath);
            posts++;
            sales.Bank = counts;
            if (!allocation) screen.Item = item with { Decision = "unmatched", DecisionRevision = Revision + 1 };
            if (lostReply) throw new HttpRequestException();
            return FakeHttpMessageHandler.Json(200, allocation
                ? JsonSerializer.Serialize(new AllocationReverseResultDto(part.Id, At))
                : JsonSerializer.Serialize(new BankRevertResultDto("unmatched", Revision + 1, "rejected", false, false, false)));
        };

        screen.Run((shell, payments, _) =>
        {
            var shipping = Assert.IsType<BankShippingStepsViewModel>(payments.BankTransfers!.ShippingSteps);
            Assert.True(WpfWait.Until(() => !shipping.IsLoading));
            Assert.Equal(oldStep.Id, Assert.Single(shipping.Rows).Step.Id);
            sales.Bank = counts with { ShippingPending = 0 };
            var previousTour = source.RefreshAsync();
            Task pending;
            try
            {
                WaitFor(zeroReady.Task);
                var actions = screen.RevertActions();
                actions.SelectedReasonCode = "wrong-customer";
                pending = allocation
                    ? actions.ReverseAllocationAsync(Assert.Single(actions.Allocations))
                    : actions.RevertAsync();
                Assert.True(WpfWait.Until(() => actions.ResultMessage is not null));
                Assert.Equal(lostReply ? "İşlemin sonucu doğrulanamadı. Listeyi yenileyin."
                    : allocation ? "Tahsis geri alındı." : "Havale onayı geri alındı.", actions.ResultMessage);
                Assert.Equal(1, source.CurrentBankState!.Bank!.ShippingPending);
                Assert.Equal(2, Volatile.Read(ref reads));
            }
            finally { deliverZero.TrySetResult(); }

            WaitFor(previousTour);
            WaitFor(pending);
            Assert.Equal(3, Volatile.Read(ref reads));
            Assert.Equal(1, source.CurrentBankState!.Bank!.ShippingPending);
            Assert.True(WpfWait.Until(() => shipping.HasCard && !shipping.IsLoading
                && shipping.Rows.Count == 1 && shipping.Rows[0].Step.Id == newStep.Id));
            Assert.Equal(counts.Awaiting + 1, shell.PendingBankPaymentCount);
            Assert.Equal(1, posts);
        }, source);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 200)]
    [InlineData(true, 200)]
    [InlineData(false, 408)]
    [InlineData(true, 503)]
    public void GeriAlma_BelirsizYanitta_TekPostlaKartiOkurVeBelirsizligiKorur(bool allocation, int status) =>
        CheckReversalShipping(allocation, status, expectRefresh: true, uncertain: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DekontBaginiKaldirma_SifirSayactaSatisTurunuBaslatmaz(bool uncertain) =>
        CheckReversalShipping(false, 200, expectRefresh: false, uncertain: uncertain, unlink: true);

    private static void CheckReversalShipping(bool allocation, int status, bool expectRefresh,
        bool delayedCount = false, bool uncertain = false, bool unlink = false)
    {
        using var fixture = new Fixture(allocation ? "awaiting" : unlink ? "closedbyreceipt" : "approved");
        var part = new BankAllocationRowDto(Guid.NewGuid(), fixture.Request.RecordId, "payment", 40m);
        var item = fixture.Detail.OpenedItem with { Requests = new(false, [fixture.Request], [], [part]) };
        var screen = new DecisionScreen(item);
        var initial = screen.CurrentBankState;
        if (!allocation)
            screen.Publish(initial with { Bank = initial.Bank! with { Enabled = false, Revertable = true, Awaiting = 0 } });
        var zero = screen.CurrentBankState;
        if (delayedCount)
            screen.Publish(zero with { Bank = zero.Bank! with { ShippingPending = 1 } });
        var step = new ShippingStepItemDto(Guid.NewGuid(), 3, "needsdecision", "shortage", null,
            Guid.NewGuid(), 80m, item.Proposal!, null, 1, false, false, ["normal", "hold"], 40m, null, At);
        var oldStep = step with { Id = Guid.NewGuid(), PaymentId = Guid.NewGuid() };
        var refreshes = 0;
        var posts = 0;
        var stepReads = 0;
        screen.OnRefresh = () =>
        {
            refreshes++;
            var current = screen.CurrentBankState;
            Assert.Equal(0, current.Bank!.ShippingPending);
            screen.Publish(current with
            {
                ObservedAt = current.ObservedAt.AddSeconds(1),
                Bank = current.Bank! with { ShippingPending = 1 }
            });
        };
        screen.Respond = request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/api/panel/bank-transfers/shipping-steps?state=pending", request.RequestUri!.PathAndQuery);
                stepReads++;
                var page = new ShippingStepListDto([posts == 0 ? oldStep : step]);
                return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(page));
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(allocation ? $"/api/panel/payment-expectations/allocations/{part.Id:D}/reverse"
                : $"/api/panel/bank-transfers/{item.Id:D}/revert", request.RequestUri!.AbsolutePath);
            posts++;
            if (delayedCount)
                screen.ObserveWithoutNotification(zero with { ObservedAt = zero.ObservedAt.AddSeconds(1) });
            if (status == 409) return FakeHttpMessageHandler.Problem(409, "stale");
            if (!allocation) screen.Item = item with { Decision = "unmatched", DecisionRevision = Revision + 1 };
            if (status == 0) throw new HttpRequestException();
            if (uncertain) return FakeHttpMessageHandler.Empty(status);
            return FakeHttpMessageHandler.Json(200, allocation
                ? JsonSerializer.Serialize(new AllocationReverseResultDto(part.Id, At))
                : JsonSerializer.Serialize(new BankRevertResultDto("unmatched", Revision + 1,
                    unlink ? "approved" : "rejected", false, false, false)));
        };

        screen.Run((shell, payments, _) =>
        {
            var shipping = Assert.IsType<BankShippingStepsViewModel>(payments.BankTransfers!.ShippingSteps);
            Assert.True(WpfWait.Until(() => !shipping.IsLoading));
            Assert.Equal(delayedCount, shipping.HasCard);
            if (delayedCount) Assert.Equal(oldStep.Id, Assert.Single(shipping.Rows).Step.Id);
            var actions = screen.RevertActions();
            if (allocation)
                WaitFor(actions.ReverseAllocationAsync(Assert.Single(actions.Allocations)));
            else
            {
                actions.SelectedReasonCode = "wrong-customer";
                WaitFor(actions.RevertAsync());
            }

            Assert.Equal(1, posts);
            Assert.Equal(expectRefresh ? 1 : 0, refreshes);
            Assert.True(WpfWait.Until(() => !shipping.IsLoading));
            Assert.Equal((delayedCount ? 1 : 0) + refreshes, stepReads);
            Assert.Equal(expectRefresh, shipping.HasCard);
            Assert.Equal(screen.CurrentBankState.Bank!.Awaiting + refreshes, shell.PendingBankPaymentCount);
            if (expectRefresh)
                Assert.Equal(step.Id, Assert.Single(shipping.Rows).Step.Id);
            else
                Assert.Empty(shipping.Rows);
            if (uncertain)
            {
                Assert.Null(actions.RevertResult);
                Assert.Equal("İşlemin sonucu doğrulanamadı. Listeyi yenileyin.", actions.ResultMessage);
                Assert.Equal(actions.ResultMessage, payments.BankTransfers!.DecisionNotice);
            }
            Assert.Null(shell.SalesPushWarning);
        });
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

    // ── seçim listesinde hesap (spec 2026-12-21 §9.2) ─────────────────────

    private static ShippingCandidateDto BankCandidate(Guid stream, string customerId, string platform,
        string? handle, bool shippingFee = false) =>
        new(Guid.NewGuid(), 1, customerId, platform, null, 50m, stream, shippingFee, false, false, false, false, false,
            handle);

    [Fact]
    public void Banka_secim_listesi_olay_fiksturunde_hesap_dokumu_gosterir()
    {
        // Olay: A'nın 1, B'nin 3 siparişi tek kişide; sunucu adaylar iki satırdan geldiği için Handle'ı doldurur.
        var stream = Guid.NewGuid();
        var a = Guid.NewGuid().ToString("N");
        var b = Guid.NewGuid().ToString("N");
        var candidates = new[]
        {
            BankCandidate(stream, a, "instagram", "a_hesap"),
            BankCandidate(stream, b, "instagram", "b_hesap"),
            BankCandidate(stream, b, "instagram", "b_hesap"),
            BankCandidate(stream, b, "instagram", "b_hesap"),
        };

        var orders = MainShellViewModel.BankSelectionOrders(candidates,
            _ => throw new InvalidOperationException("Handle doluyken yerel müşteri okunmaz."));
        var vm = new ShipmentOrderSelectionViewModel(new ShipmentSelectionInput(1, 200m, new(null, null, false),
            [new ShipmentSelectionStream(stream, At, false)], orders), [new("normal", "Normal")]);

        Assert.Equal(["Instagram @a_hesap", "Instagram @b_hesap", "Instagram @b_hesap", "Instagram @b_hesap"],
            orders.Select(o => o.Account));
        Assert.Equal([a, b, b, b], orders.Select(o => o.CustomerId));
        Assert.Equal("Bu kolide 2 hesabın etiketi var: Instagram @b_hesap 3 · Instagram @a_hesap 1.", vm.AccountBreakdown);
        Assert.All(vm.Groups.Single().Products, row => Assert.NotNull(row.AccountText));
    }

    [Fact]
    public void Banka_adayinda_Handle_yoksa_yerel_musteriden_kurulur()
    {
        using var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var customers = new CustomerRepository(db);
        var known = Guid.NewGuid().ToString("N");
        var username = $"yerel_{Guid.NewGuid():N}"[..16];
        customers.Insert(new Customer(known, "tiktok", username, null, null, 100, 100, false, null, null, 0, 0m,
            BlacklistedAt: null, Address: null, Phone: null));
        var unknown = Guid.NewGuid().ToString("N");
        var stream = Guid.NewGuid();
        var reads = new List<string>();

        var orders = MainShellViewModel.BankSelectionOrders(
            [BankCandidate(stream, known, "tiktok", null), BankCandidate(stream, known, "tiktok", null),
             BankCandidate(stream, unknown, "tiktok", null), BankCandidate(stream, known, "tiktok", "(silinmiş hesap)")],
            id =>
            {
                reads.Add(id);
                return OrderDeck.App.Formatting.CustomerIdentityText.AccountText(customers, id);
            });

        Assert.Equal([$"TikTok @{username}", $"TikTok @{username}", "(bilinmeyen hesap)", "(silinmiş hesap)"],
            orders.Select(o => o.Account));
        Assert.Equal([known, unknown], reads);
    }

    [Theory]
    // YouTube'da sunucunun Handle'ı handle, Ad Soyad ya da yer tutucu olabilir (CustomerIdentity.HandleOf): "@" eklenmez,
    // yerel AccountText kuralı da Ad Soyad ve yer tutucunun başına "@" koymaz.
    [InlineData("youtube", "@kanal_adi", "YouTube @kanal_adi")]
    [InlineData("youtube", "Örnek Kişi", "YouTube Örnek Kişi")]
    [InlineData("youtube", "YouTube …a1B2", "YouTube YouTube …a1B2")]
    [InlineData("youtube", "UCabcdefghijklmnopqrstuv", "YouTube YouTube …stuv")]
    [InlineData("instagram", "kullanici", "Instagram @kullanici")]
    [InlineData("instagram", "@kullanici", "Instagram @kullanici")]
    public void Banka_adayinda_Handle_yalniz_gercek_taniticiya_at_ekler(string platform, string handle, string expected)
    {
        var stream = Guid.NewGuid();
        var orders = MainShellViewModel.BankSelectionOrders(
            [BankCandidate(stream, Guid.NewGuid().ToString("N"), platform, handle)],
            _ => throw new InvalidOperationException("Handle doluyken yerel müşteri okunmaz."));

        Assert.Equal(expected, orders.Single().Account);
    }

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
            source.Setup(s => s.GetBankObservation(null)).Returns(() => observed);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Tahsis_AcilisYanitiDogrulamazsa_GeriAlinmazVeIstekSurumuKorunur(bool changed)
    {
        using var fixture = new Fixture();
        var request = fixture.Request;
        var stale = new BankAllocationRowDto(Guid.NewGuid(), Guid.NewGuid(), "payment", 40m);
        var kept = stale with { Id = Guid.NewGuid(), RecordId = Guid.NewGuid() };
        var listed = new BankRequestsDto(false, [request], [], [stale, kept]);
        var screen = new DecisionScreen(fixture.Detail.OpenedItem with { Requests = listed })
        {
            OpeningRequests = listed with
            {
                Rows = [request with { Version = request.Version + 1, Selected = false }],
                Allocations = changed ? [stale with { RecordId = Guid.NewGuid() }, kept] : [kept]
            }
        };
        var posts = 0;
        screen.Respond = message =>
        {
            if (message.Method == HttpMethod.Post) posts++;
            return FakeHttpMessageHandler.Problem(409, "stale");
        };

        screen.Run((_, _, vm) =>
        {
            var revert = screen.RevertActions();
            WaitFor(revert.ReverseAllocationAsync(stale));
            Assert.Equal(0, posts);
            Assert.False(revert.CanReverseAllocation(stale));
            Assert.Equal(kept, Assert.Single(revert.Allocations));
            Assert.True(revert.CanReverseAllocation(kept));
            Assert.True(vm.TryBuildConfirm(Guid.NewGuid(), out var intent));
            Assert.Equal(new BankConfirmRequestRow(request.RecordId, request.Version),
                Assert.Single(intent!.Request.PaymentRequests!));
        });
    }

    [Fact]
    public void Tahsis_SeciliDekontGecersizlesipSonrakiTurdaTahsisKalkinca_AcikOnayGonderilmez()
    {
        using var fixture = new Fixture();
        var part = new BankAllocationRowDto(Guid.NewGuid(), Guid.NewGuid(), "payment", 40m);
        var listed = new BankRequestsDto(false, [fixture.Request], [fixture.Receipt], [part]);
        var screen = new DecisionScreen(fixture.Detail.OpenedItem with { Requests = listed });
        var posts = 0;
        screen.Respond = message =>
        {
            if (message.Method == HttpMethod.Post) posts++;
            return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(screen.Item.Requests));
        };

        screen.Run((_, payments, vm) =>
        {
            var revert = screen.RevertActions();
            var view = Assert.IsType<BankTransferDecisionDrawer>(screen.Stack.Top!.Content);
            var window = WpfWait.OffScreenWindow(new DrawerHost { DataContext = screen.Stack }, 400, 600);
            try
            {
                ThemeTestHost.Pump();
                var choice = Assert.Single(vm.Requests);
                choice.IsSelected = false;
                vm.SelectedReceipt = Assert.Single(vm.Receipts);
                Click(Assert.Single(VisualDescendants<Button>(view), b => Equals(b.Content, "Tahsisi geri al")));
                var confirmation = screen.Stack.Top!;
                Assert.IsType<MessageDrawer>(confirmation.Content);

                screen.Item = screen.Item with { Requests = listed with { Receipts = [] } };
                screen.PublishNext();
                Assert.True(WpfWait.Until(() => !payments.BankTransfers!.IsLoading &&
                    vm.RequestNotice?.Contains("Dekont bilgisi değişti", StringComparison.Ordinal) == true));
                Assert.False(vm.CanConfirm);
                Assert.False(revert.CanReverseAllocation(part));
                screen.Item = screen.Item with { Requests = listed with { Receipts = [], Allocations = [] } };
                screen.PublishNext();
                Assert.True(WpfWait.Until(() => !payments.BankTransfers!.IsLoading));
                Assert.Equal(3, screen.PageReads);
                Assert.Same(confirmation, screen.Stack.Top);
                confirmation.Close(true);
                ThemeTestHost.Pump();
                WaitFor(revert.ReverseAllocationAsync(part));
                Assert.Equal(0, posts);
                Assert.False(revert.CanReverseAllocation(part));
                Assert.Same(choice, Assert.Single(vm.Requests));
                Assert.False(choice.IsSelected);
                Assert.Equal(fixture.Receipt, vm.SelectedReceipt);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void EsitTutarliTahsisler_FarkliIstegiGosterirVeSecileniGeriAlir()
    {
        using var fixture = new Fixture();
        var first = new BankAllocationRowDto(Guid.NewGuid(), Guid.NewGuid(), "payment", 40m,
            $"session:{Guid.NewGuid():N}", At.AddDays(-1));
        var second = first with { Id = Guid.NewGuid(), RecordId = Guid.NewGuid(), ScopeKey = "cumulative", RequestedAt = At };
        var screen = new DecisionScreen(fixture.Detail.OpenedItem with { Requests = new(false, [], [], [first, second]) });
        var posts = new List<string>();
        screen.Respond = request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            posts.Add(request.RequestUri!.AbsolutePath);
            return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new AllocationReverseResultDto(second.Id, At)));
        };

        screen.Run((_, _, detail) =>
        {
            var revert = screen.RevertActions();
            Assert.Empty(detail.Requests);
            var view = Assert.IsType<BankTransferDecisionDrawer>(screen.Stack.Top!.Content);
            var window = WpfWait.OffScreenWindow(new DrawerHost { DataContext = screen.Stack }, 400, 600);
            try
            {
                ThemeTestHost.Pump();
                var buttons = VisualDescendants<Button>(view).Where(b => Equals(b.Content, "Tahsisi geri al")).ToArray();
                Assert.Equal(2, buttons.Length);
                var tr = CultureInfo.GetCultureInfo("tr-TR");
                foreach (var (button, row) in buttons.Zip(new[] { first, second }))
                {
                    var label = string.Join(" ", VisualDescendants<TextBlock>(VisualTreeHelper.GetParent(button))
                        .Where(t => t.IsVisible).Select(t => t.Text));
                    Assert.Contains("40,00", label);
                    Assert.Contains(row.RecordId.ToString("N"), label);
                    Assert.Contains(row.ScopeKey!, label);
                    Assert.Contains(row.RequestedAt!.Value.LocalDateTime.ToString("g", tr), label);
                    Assert.Contains(row.RecordId.ToString("N"), AutomationProperties.GetName(button));
                }

                Click(buttons[1]);
                var confirm = Assert.IsType<MessageDrawer>(screen.Stack.Top!.Content);
                var message = Assert.IsType<TextBlock>(confirm.FindName("MessageText")).Text;
                Assert.Contains("40,00", message);
                Assert.Contains(second.ScopeKey!, message);
                Assert.Contains(At.LocalDateTime.ToString("g", tr), message);
                Assert.Contains(second.RecordId.ToString("N"), message);
                Assert.DoesNotContain(first.RecordId.ToString("N"), message);
                Assert.Empty(posts);
                Click(Assert.IsType<Button>(confirm.FindName("ConfirmButton")));
                Assert.True(WpfWait.Until(() => revert.ResultMessage == "Tahsis geri alındı." && !revert.IsBusy));
                Assert.Equal($"/api/panel/payment-expectations/allocations/{second.Id:D}/reverse", Assert.Single(posts));
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData("tahsis")]
    [InlineData("liste")]
    [InlineData("yenileme")]
    [InlineData("izin")]
    [InlineData("kapsam")]
    public void BankaIslemleri_ModalAcmaz_OnaySonrasiKapsamiDogrular(string change)
    {
        using var fixture = new Fixture();
        var part = new BankAllocationRowDto(Guid.NewGuid(), fixture.Request.RecordId, "payment", 40m,
            fixture.Request.ScopeKey, At);
        var screen = new DecisionScreen(fixture.Detail.OpenedItem with { Requests = new(false, [], [], [part]) });
        var posts = 0;
        screen.Respond = request =>
        {
            if (request.Method == HttpMethod.Post) posts++;
            return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new BankRequestsDto(false, [], [], [])));
        };

        screen.Run((_, payments, vm) =>
        {
            var owner = screen.Stack.Top!;
            var view = Assert.IsType<BankTransferDecisionDrawer>(owner.Content);
            var window = WpfWait.OffScreenWindow(new DrawerHost { DataContext = screen.Stack }, 400, 600);
            try
            {
                ThemeTestHost.Pump();
                vm.OpenLocalCustomer();
                var notice = Assert.IsType<MessageDrawer>(screen.Stack.Top!.Content);
                Assert.Equal("Bu müşterinin yerel kaydı bulunamadı.", Assert.IsType<TextBlock>(notice.FindName("MessageText")).Text);
                Assert.True(screen.Stack.CloseTop());
                Assert.Same(owner, screen.Stack.Top);
                ThemeTestHost.Pump();

                Click(Assert.Single(VisualDescendants<Button>(view), b => Equals(b.Content, "Tahsisi geri al")));
                var confirmation = screen.Stack.Top!;
                Assert.IsType<MessageDrawer>(confirmation.Content);
                Assert.False(owner.IsTop);
                if (change == "kapsam")
                {
                    var unrelated = screen.Stack.ShowAsync("Bağımsız", _ => new Border());
                    screen.Publish(screen.CurrentBankState with { AuthGeneration = screen.CurrentBankState.AuthGeneration + 1 });
                    WaitFor(screen.Opening!);
                    Assert.True(confirmation.Completion.IsCompletedSuccessfully);
                    Assert.False(confirmation.Completion.GetAwaiter().GetResult());
                    Assert.False(unrelated.IsCompleted);
                    Assert.True(screen.Stack.CloseTop());
                    Assert.DoesNotContain(owner, screen.Stack.Items);
                }
                else
                {
                    var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (change == "tahsis")
                    {
                        WaitFor(vm.SelectCustomerAsync(fixture.CustomerId));
                        Assert.Empty(vm.Allocations);
                    }
                    else if (change == "liste")
                    {
                        // Öbür PC'nin geri aldığı tahsis satış turunda listeden düşer. Dekontlar değişmez.
                        var readVersion = vm.RequestReadVersion;
                        screen.Item = screen.Item with { Requests = new(false, [], [], []) };
                        screen.PublishNext();
                        Assert.True(WpfWait.Until(() => !payments.BankTransfers!.IsLoading));
                        Assert.Equal(readVersion, vm.RequestReadVersion);
                        Assert.Empty(vm.Allocations);
                    }
                    else if (change == "yenileme")
                    {
                        // İlk sayfada bulunmayan havalenin müşteri okuması henüz dönmedi.
                        screen.RespondAsync = request =>
                        {
                            if (request.Method == HttpMethod.Get) return pending.Task;
                            posts++;
                            return Task.FromResult(FakeHttpMessageHandler.Problem(409, "stale"));
                        };
                        vm.OnPageRead(new([], null), screen.CurrentBankState.Bank!);
                        Assert.False(vm.CanConfirm);
                    }
                    else vm.OnListReadFailed();
                    confirmation.Close(true);
                    Assert.Same(owner, screen.Stack.Top);
                    if (change == "yenileme")
                    {
                        ThemeTestHost.Pump();
                        pending.SetResult(FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new BankRequestsDto(false, [], [], []))));
                        Assert.True(WpfWait.Until(() => vm.Allocations.Count == 0));
                    }
                }
                ThemeTestHost.Pump();
                if (change == "liste")
                {
                    var message = Assert.IsType<TextBlock>(view.FindName("RevertResultMessage"));
                    Assert.True(WpfWait.Until(() =>
                    {
                        if (!message.IsVisible || message.ActualHeight <= 0) return false;
                        var y = message.TranslatePoint(new Point(), view).Y;
                        return y >= 0 && y + message.ActualHeight <= view.ActualHeight + 1;
                    }));
                    Assert.Contains("geri alma isteği gönderilmedi", message.Text);
                }
                Assert.Equal(0, posts);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TahsisOnayi_YenilemeBaslarsa_BildirirVeYalnizYeniOnayiGonderir(bool readCompleted)
    {
        using var fixture = new Fixture();
        var part = new BankAllocationRowDto(Guid.NewGuid(), Guid.NewGuid(), "payment", 40m);
        var details = new BankRequestsDto(false, [fixture.Request], [], [part]);
        var screen = new DecisionScreen(fixture.Detail.OpenedItem with { Requests = details });
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = 0;
        screen.RespondAsync = request =>
        {
            if (request.Method == HttpMethod.Get) return pending.Task;
            Assert.Equal($"/api/panel/payment-expectations/allocations/{part.Id:D}/reverse", request.RequestUri!.AbsolutePath);
            posts++;
            return Task.FromResult(FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new AllocationReverseResultDto(part.Id, At))));
        };

        screen.Run((_, _, vm) =>
        {
            var owner = screen.Stack.Top!;
            var revert = screen.RevertActions();
            var view = Assert.IsType<BankTransferDecisionDrawer>(owner.Content);
            var window = WpfWait.OffScreenWindow(new DrawerHost { DataContext = screen.Stack }, 400, 600);
            try
            {
                ThemeTestHost.Pump();
                Button ReverseButton() => Assert.Single(VisualDescendants<Button>(view), b => Equals(b.Content, "Tahsisi geri al"));
                void CompleteRead()
                {
                    pending.SetResult(FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(details)));
                    Assert.True(WpfWait.Until(() => !vm.IsReadingRequests));
                }

                Click(ReverseButton());
                var confirmation = screen.Stack.Top!;
                Assert.IsType<MessageDrawer>(confirmation.Content);
                vm.OnPageRead(new([], null), screen.CurrentBankState.Bank!);
                Assert.True(vm.IsReadingRequests);
                if (readCompleted) CompleteRead();
                confirmation.Close(true);
                const string notice = "Tahsis bilgileri yenilenirken geri alma isteği gönderilmedi. Tahsis hâlâ listedeyse bilgileri kontrol edip yeniden onaylayın.";
                Assert.True(WpfWait.Until(() => revert.ResultMessage == notice));
                Assert.Same(owner, screen.Stack.Top);
                if (!readCompleted)
                {
                    ThemeTestHost.Pump();
                    Assert.False(ReverseButton().IsEnabled);
                    WaitFor(revert.ReverseAllocationAsync(part));
                    Assert.Equal(0, posts);
                    CompleteRead();
                }
                ThemeTestHost.Pump();
                window.UpdateLayout();
                var message = Assert.Single(VisualDescendants<TextBlock>(view), t => t.IsVisible && t.Text == notice);
                var origin = message.TranslatePoint(new Point(), view);
                Assert.True(origin.Y >= 0 && origin.Y + message.ActualHeight <= view.ActualHeight + 1);
                Assert.True(ReverseButton().IsEnabled);
                Assert.Equal(0, posts);
                Click(ReverseButton());
                var retry = screen.Stack.Top!;
                Assert.NotSame(confirmation, retry);
                Assert.IsType<MessageDrawer>(retry.Content);
                Assert.Equal(0, posts);
                retry.Close(true);
                Assert.True(WpfWait.Until(() => !revert.IsBusy && revert.ResultMessage == "Tahsis geri alındı."));
                Assert.Equal(1, posts);
            }
            finally { window.Close(); }
        });
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

    [Fact]
    public void BaskaMusteri_ListeHatasinda_AramayiIptalEderVeBagimsizCekmeceyiKorur()
    {
        using var fixture = new Fixture();
        var screen = new DecisionScreen(fixture.Detail.OpenedItem);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var searches = 0;
        screen.RespondAsync = request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/panel/bank-transfers/customers", request.RequestUri!.AbsolutePath);
            searches++;
            return response.Task;
        };

        screen.Run((_, payments, vm) =>
        {
            var owner = screen.Stack.Top!;
            var view = Assert.IsType<BankTransferDecisionDrawer>(owner.Content);
            var window = WpfWait.OffScreenWindow(new DrawerHost { DataContext = screen.Stack }, 400, 600);
            try
            {
                ThemeTestHost.Pump();
                Click(Assert.Single(VisualDescendants<Button>(view), b => Equals(b.Content, "Başka müşteri")));
                ThemeTestHost.Pump();
                var picker = screen.Stack.Top!;
                Assert.NotSame(owner, picker);
                var content = Assert.IsAssignableFrom<FrameworkElement>(picker.Content);
                var input = Assert.Single(VisualDescendants<TextBox>(content));
                var button = Assert.Single(VisualDescendants<Button>(content), b => Equals(b.Content, "Ara"));
                Assert.True(button.IsEnabled);
                input.SetCurrentValue(TextBox.TextProperty, "aday");
                var search = vm.SearchCustomersAsync();
                Assert.False(search.IsCompleted);
                Assert.True(screen.SearchToken.CanBeCanceled);

                var unrelated = screen.Stack.ShowAsync("Bağımsız", _ => new Border());
                screen.FailPageRead = true;
                screen.PublishNext();
                const string reason = "Havale listesi okunamadı. Listeyi yenileyip havaleyi yeniden seçin.";
                Assert.True(WpfWait.Until(() => !payments.BankTransfers!.IsLoading && vm.DecisionBlockReason == reason));
                Assert.True(screen.SearchToken.IsCancellationRequested);
                var late = new BankCustomerHitDto(Guid.NewGuid().ToString("N"), "aday", null, "tiktok");
                response.SetResult(FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new[] { late })));
                WaitFor(search);
                Assert.Empty(vm.SearchResults);
                Assert.Null(vm.SearchNotice);
                Assert.False(unrelated.IsCompleted);
                Assert.True(screen.Stack.CloseTop());
                ThemeTestHost.Pump();
                Assert.Same(picker, screen.Stack.Top);
                Assert.Contains(VisualDescendants<TextBlock>(content), t => t.IsVisible && t.Text == reason);
                Assert.False(input.IsEnabled);
                Assert.False(button.IsEnabled);
                WaitFor(vm.SearchCustomersAsync());
                Assert.Equal(1, searches);
                Assert.True(screen.Stack.CloseTop());
                Assert.Same(owner, screen.Stack.Top);
                Assert.Equal(fixture.CustomerId, vm.SelectedCustomer!.Id);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void BaskaMusteri_Escape_YalnizAramayiKapatir() =>
        ShipmentOrderSelectionDrawerTests.WithShell((window, stack, pages) =>
        {
            using var fixture = new Fixture();
            var item = fixture.Detail.OpenedItem;
            var response = new TaskCompletionSource<BankApiResult<IReadOnlyList<BankCustomerHitDto>>>();
            CancellationToken search = default;
            using var detail = new BankTransferDecisionViewModel(item, fixture.OpenedScope, () => fixture.CurrentScope,
                () => true, (_, _, _, _) => Task.FromResult(new BankApiResult<BankRequestsDto>(item.Requests, 200, null)),
                (_, _, token) => { search = token; return response.Task; });
            var done = stack.ShowAsync("Havale ayrıntısı", d =>
                BankTransferDecisionDrawer.Create(d, detail, showChildAsync: stack.ShowAsync));
            var owner = stack.Top!;
            ThemeTestHost.Pump();
            var request = Assert.Single(detail.Requests);
            request.IsSelected = false;
            detail.SelectedReceipt = Assert.Single(detail.Receipts);
            var open = Assert.Single(VisualDescendants<Button>(window), b => Equals(b.Content, "Başka müşteri"));
            Click(open);
            ThemeTestHost.Pump();
            Assert.Equal(2, stack.Items.Count);
            var picker = Assert.IsAssignableFrom<FrameworkElement>(stack.Top!.Content);
            var input = Assert.Single(VisualDescendants<TextBox>(picker));
            input.SetCurrentValue(TextBox.TextProperty, "aday");
            Click(Assert.Single(VisualDescendants<Button>(picker), b => Equals(b.Content, "Ara")));
            Assert.True(search.CanBeCanceled);

            ShipmentOrderSelectionDrawerTests.PressEscape(window, input);
            Assert.True(search.IsCancellationRequested);
            response.SetResult(new([new(Guid.NewGuid().ToString("N"), "aday", null, "tiktok")], 200, null));
            ThemeTestHost.Pump();
            Assert.Same(owner, Assert.Single(stack.Items));
            Assert.False(done.IsCompleted);
            Assert.Empty(detail.SearchResults);
            Assert.Equal(fixture.CustomerId, detail.SelectedCustomer!.Id);
            Assert.Same(request, Assert.Single(detail.Requests));
            Assert.False(request.IsSelected);
            Assert.Equal(fixture.Receipt, detail.SelectedReceipt);
            ShipmentOrderSelectionDrawerTests.PressEscape(window, open);
            Assert.True(done.IsCompletedSuccessfully);
            Assert.False(done.Result);
            Assert.Empty(stack.Items);
        });

    [Theory]
    [InlineData(960)]
    [InlineData(1366)]
    public void MusteriSecimi_UzunAdVePlatform_TamGorunur(int width) =>
        ShipmentOrderSelectionDrawerTests.WithShell((window, stack, pages) =>
        {
            window.Width = width;
            window.Height = 768;
            using var fixture = new Fixture();
            var hit = new BankCustomerHitDto(Guid.NewGuid().ToString("N"), new string('u', 90), new string('M', 120), "tiktok");
            var item = fixture.Detail.OpenedItem with { Proposal = new(fixture.CustomerId.ToString("N"), hit.Username, hit.Platform) };
            using var detail = new BankTransferDecisionViewModel(item, fixture.OpenedScope, () => fixture.CurrentScope,
                () => true, (_, _, _, _) => Task.FromResult(new BankApiResult<BankRequestsDto>(item.Requests, 200, null)),
                (_, _, _) => Task.FromResult(new BankApiResult<IReadOnlyList<BankCustomerHitDto>>([hit], 200, null)));
            _ = stack.ShowAsync("Havale ayrıntısı", d =>
                BankTransferDecisionDrawer.Create(d, detail, showChildAsync: stack.ShowAsync));
            ThemeTestHost.Pump();
            var view = Assert.IsType<BankTransferDecisionDrawer>(stack.Top!.Content);
            CheckChoice(view, detail.Proposal!);
            Click(Assert.Single(VisualDescendants<Button>(view), b => Equals(b.Content, "Başka müşteri")));
            ThemeTestHost.Pump();
            var picker = Assert.IsAssignableFrom<FrameworkElement>(stack.Top!.Content);
            detail.SearchText = "aday";
            Click(Assert.Single(VisualDescendants<Button>(picker), b => Equals(b.Content, "Ara")));
            ThemeTestHost.Pump();
            var customer = Assert.Single(detail.SearchResults);
            var button = CheckChoice(picker, customer);
            Click(button);
            Assert.True(WpfWait.Until(() => detail.SelectedCustomer == customer));
            Assert.Same(view, Assert.Single(stack.Items).Content);
            Assert.True(stack.CloseTop());

            static Button CheckChoice(FrameworkElement root, BankTransferDecisionViewModel.Customer customer)
            {
                var button = Assert.Single(VisualDescendants<Button>(root), b => ReferenceEquals(b.DataContext, customer));
                var text = Assert.IsType<TextBlock>(button.Content);
                Assert.Equal(customer.Display, text.Text);
                Assert.EndsWith("tiktok", text.Text);
                Assert.Equal(TextWrapping.Wrap, text.TextWrapping);
                Assert.True(text.ActualHeight > text.FontSize * 2);
                Assert.True(button.ActualHeight > (double)button.FindResource("OD.Layout.ButtonHeight"));
                var origin = text.TranslatePoint(new Point(), button);
                Assert.True(origin.Y >= 0 && origin.Y + text.ActualHeight <= button.ActualHeight + 1);
                Assert.True(origin.X >= 0 && origin.X + text.ActualWidth <= button.ActualWidth + 1);
                return button;
            }
        });

    [Theory]
    [InlineData(960)]
    [InlineData(1366)]
    public void OdemeIstegi_KaydirmaAcikken_UzunYayinVeMirasKapsamiKutununIcindeKalir(int width) =>
        ShipmentOrderSelectionDrawerTests.WithShell((window, stack, pages) =>
        {
            window.Width = width;
            window.Height = 768;
            using var fixture = new Fixture();
            // Geniş hex harfleriyle uzun bir yayın kapsamını her koşuda aynı şekilde zorla.
            var sessionId = new string('D', 28) + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
            var session = fixture.Request with { ScopeKey = $"session:{sessionId}" };
            var legacy = session with { RecordId = Guid.NewGuid(), ScopeKey = "legacy:" + new string('M', 120) + "X" };
            var rows = new[] { session, legacy, fixture.Request with { RecordId = Guid.NewGuid() } };
            var item = fixture.Detail.OpenedItem with { Requests = new(false, rows, [], []) };
            using var detail = new BankTransferDecisionViewModel(item, fixture.OpenedScope, () => fixture.CurrentScope,
                () => true, (_, _, _, _) => Task.FromResult(new BankApiResult<BankRequestsDto>(item.Requests, 200, null)),
                (_, _, _) => throw new InvalidOperationException());
            _ = stack.ShowAsync("Havale ayrıntısı", d => BankTransferDecisionDrawer.Create(d, detail));
            var view = Assert.IsType<BankTransferDecisionDrawer>(stack.Top!.Content);
            ThemeTestHost.Pump();
            window.UpdateLayout();
            var scroll = Assert.IsType<ScrollViewer>(view.Content);
            Assert.True(scroll.ScrollableHeight > 0);
            Assert.Equal(0d, scroll.ScrollableWidth);
            foreach (var row in new[] { session, legacy })
            {
                var box = Assert.Single(VisualDescendants<CheckBox>(view),
                    b => b.DataContext is BankTransferDecisionViewModel.RequestChoice choice && choice.Row == row);
                Assert.Equal(row.ScopeKey, AutomationProperties.GetName(box));
                var label = Assert.Single(VisualDescendants<TextBlock>(view), t => t.Text == row.ScopeKey);
                Assert.Equal(TextWrapping.Wrap, label.TextWrapping);
                Assert.Equal(TextTrimming.None, label.TextTrimming);
                var end = label.ContentEnd.GetInsertionPosition(System.Windows.Documents.LogicalDirection.Backward);
                label.BringIntoView();
                ThemeTestHost.Pump();
                window.UpdateLayout();
                var last = end.GetCharacterRect(System.Windows.Documents.LogicalDirection.Backward);
                Assert.False(last.IsEmpty);
                Assert.True(last.Right <= label.ActualWidth + 1 && last.Bottom <= label.ActualHeight + 1);
                if (row == legacy) Assert.True(label.ActualHeight > label.FontSize * 2);
                var origin = label.TranslatePoint(new Point(), box);
                Assert.True(origin.X >= 0 && origin.X + label.ActualWidth <= box.ActualWidth + 1);
                Assert.True(origin.Y >= 0 && origin.Y + label.ActualHeight <= box.ActualHeight + 1);
                var corner = label.TranslatePoint(new Point(label.ActualWidth, label.ActualHeight), scroll);
                Assert.True(corner.X <= scroll.ViewportWidth + 1 && corner.Y <= scroll.ViewportHeight + 1);
                var point = label.TranslatePoint(new Point(3, label.ActualHeight - 4), view);
                var hit = Assert.IsAssignableFrom<DependencyObject>(view.InputHitTest(point));
                Assert.True(hit == box || box.IsAncestorOf(hit), "Kapsamın son satırı da kutuyu seçebilmeli.");
            }
            Assert.True(stack.CloseTop());
        });

    [Fact]
    public void OdemeIstegi_TabIleGezince_OdakCercevesiTasinir() =>
        ShipmentOrderSelectionDrawerTests.WithShell((window, stack, pages) =>
        {
            using var fixture = new Fixture();
            var first = fixture.Request with { Selected = false };
            var second = first with { RecordId = Guid.NewGuid(), ScopeKey = "cumulative" };
            var item = fixture.Detail.OpenedItem with { Requests = new(false, [first, second], [], []) };
            using var detail = new BankTransferDecisionViewModel(item, fixture.OpenedScope, () => fixture.CurrentScope,
                () => true, (_, _, _, _) => Task.FromResult(new BankApiResult<BankRequestsDto>(item.Requests, 200, null)),
                (_, _, _) => throw new InvalidOperationException());
            _ = stack.ShowAsync("Havale ayrıntısı", d => BankTransferDecisionDrawer.Create(d, detail));
            var view = Assert.IsType<BankTransferDecisionDrawer>(stack.Top!.Content);
            ThemeTestHost.Pump();
            var boxes = VisualDescendants<CheckBox>(view).Where(b => b.IsVisible).ToArray();
            Assert.Equal(2, boxes.Length);
            var frames = boxes.Select(box => Assert.IsType<Border>(
                VisualTreeHelper.GetParent(Assert.IsType<Grid>(VisualTreeHelper.GetParent(box))))).ToArray();
            var accent = view.FindResource("OD.Brush.Accent");
            boxes[0].Focus();
            Assert.Same(boxes[0], FocusManager.GetFocusedElement(window));
            Assert.Same(accent, frames[0].BorderBrush);
            Assert.NotSame(accent, frames[1].BorderBrush);
            Assert.True(boxes[0].MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            Assert.Same(boxes[1], FocusManager.GetFocusedElement(window));
            Assert.NotSame(accent, frames[0].BorderBrush);
            Assert.Same(accent, frames[1].BorderBrush);

            foreach (var routedEvent in new[] { Keyboard.KeyDownEvent, Keyboard.KeyUpEvent })
                InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(boxes[1])!, 0, Key.Space) { RoutedEvent = routedEvent, Source = boxes[1] });
            Assert.False(detail.Requests[0].IsSelected);
            Assert.True(detail.Requests[1].IsSelected);
            Assert.True(stack.CloseTop());
        });

    private static string TransferName(BankTransferItem item) =>
        string.Format(CultureInfo.GetCultureInfo("tr-TR"), "Havale ayrıntısını aç · {0:N2} ₺ · {1:g}",
            item.Amount, item.OccurredAt.LocalDateTime);

    [Fact]
    public void BankaSatirlari_OtomasyonAdlari_AyirtEdilebilir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            using var fixture = new Fixture();
            var first = fixture.Detail.OpenedItem with
            {
                Proposal = new(Guid.NewGuid().ToString("N"), "aday_1", "instagram"),
                Description = "gizli açıklama", IbanMasked = "maskeli alan"
            };
            var second = first with
            {
                Id = Guid.NewGuid(), Amount = 75m, OccurredAt = At.AddMinutes(1),
                Proposal = new(Guid.NewGuid().ToString("N"), "aday_2", "tiktok")
            };
            var items = new[] { first, second };
            var steps = items.Select(item => new ShippingStepItemDto(Guid.NewGuid(), 3, "needsdecision", "shortage",
                null, Guid.NewGuid(), item.Amount, item.Proposal!, null, 1, false, false, ["normal"], 40m, null, At)).ToArray();
            steps[1] = steps[1] with { Customer = steps[1].Customer with { Username = null } };
            var state = fixture.OpenedScope with { Bank = fixture.OpenedScope.Bank! with { ShippingPending = 2 } };
            var shipping = new BankShippingStepsViewModel(() => state, (_, _) =>
                Task.FromResult(new BankApiResult<ShippingStepListDto>(new(steps), 200, null)));
            var transfers = new BankTransfersViewModel(() => state, (_, _, _, _) =>
                Task.FromResult(new BankApiResult<BankTransferPage>(new(items, null), 200, null))) { ShippingSteps = shipping };
            WaitFor(transfers.ActivateAsync());
            WaitFor(shipping.ActivateAsync());
            var view = new BankTransfersView { DataContext = transfers };
            var window = WpfWait.OffScreenWindow(view, 400, 650);
            try
            {
                ThemeTestHost.Pump();
                var buttons = VisualDescendants<Button>(view).Where(b => b.IsVisible).ToArray();
                foreach (var (item, step) in items.Zip(steps))
                {
                    var customer = item.Proposal!;
                    var transfer = Assert.Single(buttons, b => Equals(b.CommandParameter, item));
                    var decide = Assert.Single(buttons, b => b.CommandParameter is BankShippingStepsViewModel.Row row
                        && row.Step.Id == step.Id);
                    Assert.Equal($"{TransferName(item)} · Önerilen müşteri · {customer.Username} · {customer.Platform}",
                        AutomationProperties.GetName(transfer));
                    var amount = step.Amount.ToString("N2", CultureInfo.GetCultureInfo("tr-TR"));
                    var username = step.Customer.Username ?? "Müşteri adı yok";
                    Assert.Equal($"Karar ver · {username} · {customer.Platform} · {amount} ₺", AutomationProperties.GetName(decide));
                }
            }
            finally { window.Close(); }
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public void HavaleSatiri_OdemeMusterisiBilinmeyenDekontta_EskiOneriyiOkumaz()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            using var fixture = new Fixture();
            var proposal = new BankCustomerRef(Guid.NewGuid().ToString("N"), "aday_1", "instagram");
            var chosen = new BankCustomerRef(Guid.NewGuid().ToString("N"), "aday_2", "tiktok");
            // Müşterisi bilinmeyen dekontta kararın hedefi ödeme müşterisi olarak dönmez.
            var unknown = fixture.Detail.OpenedItem with
            {
                Decision = "closedbyreceipt", PaymentId = Guid.NewGuid(), ApprovalSource = "receipthuman",
                Customer = null, Proposal = proposal, Requests = null
            };
            var known = unknown with { Id = Guid.NewGuid(), PaymentId = Guid.NewGuid(), Customer = chosen };
            var manual = fixture.Detail.OpenedItem with { Decision = "unmatched", Proposal = proposal, ManualCustomer = chosen };
            var vm = new BankTransfersViewModel(() => fixture.CurrentScope, (_, lane, _, _) =>
                Task.FromResult(new BankApiResult<BankTransferPage>(new(lane switch
                {
                    "approved" => [unknown, known],
                    "unmatched" => [manual],
                    _ => []
                }, null), 200, null)));
            WaitFor(vm.ActivateAsync());
            WaitFor(vm.SelectLaneAsync(BankTransferLane.Approved));
            var view = new BankTransfersView { DataContext = vm };
            var window = WpfWait.OffScreenWindow(view, 400, 650);
            try
            {
                string NameOf(BankTransferItem item) => AutomationProperties.GetName(Assert.Single(
                    VisualDescendants<Button>(view), b => Equals(b.CommandParameter, item)));
                ThemeTestHost.Pump();
                Assert.Equal(TransferName(unknown), NameOf(unknown));
                Assert.Equal($"{TransferName(known)} · Ödeme müşterisi · {chosen.Username} · {chosen.Platform}", NameOf(known));
                WaitFor(vm.SelectLaneAsync(BankTransferLane.Unmatched));
                ThemeTestHost.Pump();
                Assert.Equal($"{TransferName(manual)} · Elle eşlenen müşteri · {chosen.Username} · {chosen.Platform}", NameOf(manual));
            }
            finally { window.Close(); }
        });
        Assert.Null(error);
    }

    [Theory]
    [InlineData(960)]
    [InlineData(1366)]
    public void BankaYonergesi_UzunMusteriBilgisi_Kesilmez(int width) =>
        ShipmentOrderSelectionDrawerTests.WithShell((window, stack, pages) =>
        {
            window.Width = width;
            window.Height = 768;
            var customer = new BankCustomerRef(Guid.NewGuid().ToString("N"), new string('u', 250), "instagram");
            var step = new ShippingStepItemDto(Guid.NewGuid(), 3, "needsdecision", "shortage", null, Guid.NewGuid(),
                80m, customer, null, 1, false, false, ["normal", "hold", "recipient-pays"], 40m, null, At);
            var vm = new ShipmentDirectiveDialogViewModel(step);
            _ = stack.ShowAsync("Kargo", d => new ShipmentDirectiveDrawer(d, vm));
            var view = Assert.IsType<ShipmentDirectiveDrawer>(stack.Top!.Content);
            ThemeTestHost.Pump();
            window.UpdateLayout();
            var scroll = Assert.Single(VisualDescendants<ScrollViewer>(view));
            var name = Assert.Single(VisualDescendants<TextBlock>(scroll), t => t.Text == vm.PayerNamePlaceholder);
            Assert.Equal(TextWrapping.Wrap, name.TextWrapping);
            Assert.EndsWith("instagram", name.Text);
            Assert.True(name.ActualHeight > name.FontSize * 2);
            Assert.Equal(0d, scroll.ScrollableWidth);
            Assert.True(name.ActualWidth <= scroll.ViewportWidth + 1);
            scroll.ScrollToEnd();
            ThemeTestHost.Pump();
            window.UpdateLayout();
            var buttons = VisualDescendants<Button>(view).Where(b => b.IsVisible).ToArray();
            Assert.Equal(4, buttons.Length);
            Assert.All(buttons, b =>
            {
                var p = b.TranslatePoint(new Point(), view);
                Assert.True(b.IsEnabled && p.Y >= 0 && p.Y + b.ActualHeight <= view.ActualHeight + 1);
            });
            Assert.True(stack.CloseTop());
        });

    [Theory]
    [InlineData(960)]
    [InlineData(1366)]
    public void ElleGirYonergesi_KararSirasiVeTutarDokumuKorunur(int width) =>
        ShipmentOrderSelectionDrawerTests.WithShell((window, stack, pages) =>
        {
            window.Width = width;
            window.Height = 768;
            var match = new PaymentMatcherService.MatchResult(PaymentMatcherService.MatchOutcome.ShippingShortage,
                ProductTotal: 250m, ExpectedAmount: 280m, DekontAmount: 250m, ShippingFee: 30m);
            var vm = new ShipmentDirectiveDialogViewModel(match);
            var done = stack.ShowAsync("Kargo Ücreti Eksik", d => new ShipmentDirectiveDrawer(d, vm));
            var view = Assert.IsType<ShipmentDirectiveDrawer>(stack.Top!.Content);
            ThemeTestHost.Pump();
            window.UpdateLayout();
            var texts = VisualDescendants<TextBlock>(view).Where(t => t.IsVisible).Select(t => t.Text).ToArray();
            Assert.Contains(vm.ProductTotalText, texts);
            Assert.Contains(vm.ShippingFeeText, texts);
            Assert.Contains(vm.ExpectedAmountText, texts);
            Assert.DoesNotContain(vm.PayerNamePlaceholder, texts);
            var buttons = VisualDescendants<Button>(view).Where(b => b.IsVisible).ToArray();
            Assert.Equal(new[] { "Alıcı Ödemeli", "Kargo Beklesin", "Vazgeç" },
                buttons.Select(b => Assert.IsType<string>(b.Content)));
            Assert.True(view.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)));
            Assert.Same(buttons[0], FocusManager.GetFocusedElement(window));
            Assert.True(buttons[0].MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            Assert.Same(buttons[1], FocusManager.GetFocusedElement(window));
            Click(buttons[1]);
            Assert.True(done.IsCompletedSuccessfully && done.Result);
            Assert.Equal(ShipmentDirective.Hold, vm.ChosenDirective);
        });

    [Theory]
    [InlineData(960)]
    [InlineData(1366)]
    public void MusteriOzeti_UzunKaraListeNedeninde_KaldirmaErisilebilir(int width) =>
        ShipmentOrderSelectionDrawerTests.WithShell((window, stack, pages) =>
        {
            window.Width = width;
            window.Height = 768;
            using var h = MainShellTestHarness.Build(drawers: stack);
            var vm = new CustomerDetailViewModel(h.CustomerRepo, new LabelRepository(h.Db), h.Labels,
                new GiveawayRepository(h.Db), h.Sessions, null!, stack)
            {
                IsBlacklisted = true, BlacklistReason = new string('A', 2500), RecipientPaysActive = true,
                RecipientPaysMessage = "İşaretin güncel durumu doğrulanamadı. Müşteri kartını yeniden açın."
            };
            for (var i = 0; i < 8; i++) vm.Identities.Add($"aday_{i}");
            _ = stack.ShowAsync("Müşteri Detayı", _ => CustomerDetailDrawer.Create(vm));
            var view = Assert.IsType<CustomerDetailDrawer>(stack.Top!.Content);
            ThemeTestHost.Pump();
            window.UpdateLayout();
            var button = Assert.Single(VisualDescendants<Button>(view), b => Equals(b.Content, "Alıcı ödemeli işaretini kaldır"));
            var scroll = Assert.Single(VisualDescendants<ScrollViewer>(view), s => s.IsAncestorOf(button));
            Assert.True(scroll.ScrollableHeight > 0);
            var message = Assert.Single(VisualDescendants<TextBlock>(scroll), t => t.Text == vm.RecipientPaysMessage);
            scroll.ScrollToBottom();
            ThemeTestHost.Pump();
            window.UpdateLayout();
            foreach (var element in new FrameworkElement[] { button, message })
            {
                var p = element.TranslatePoint(new Point(), scroll);
                Assert.True(element.IsVisible && p.Y >= 0 && p.Y + element.ActualHeight <= scroll.ActualHeight + 1);
            }
            Assert.True(Assert.Single(VisualDescendants<TabControl>(view)).ActualHeight > 0);
            Assert.True(stack.CloseTop());
        });

    private static void WaitFor(Task task)
    {
        Assert.True(WpfWait.Until(() => task.IsCompleted));
        task.GetAwaiter().GetResult();
    }

    private sealed class DecisionScreen(BankTransferItem item) : IBankStateSource
    {
        public BankTransferItem Item { get; set; } = item;
        public BankRequestsDto? OpeningRequests { get; init; }
        public bool FailPageRead { get; set; }
        public CancellationToken SearchToken { get; private set; }
        public CancellationToken PostToken { get; private set; }
        public BankStateObservation CurrentBankState { get; private set; } = TestBankStateSource.Observation() with
        {
            Bank = new BankCountDto(true, false, false, 1, 0, At, 0, 0, false, true)
        };
        public event EventHandler? BankStateChanged;
        public DrawerStack Stack { get; } = new();
        public MainShellTestHarness.Harness Harness { get; private set; } = null!;
        public Task? Opening { get; private set; }
        public Func<HttpRequestMessage, HttpResponseMessage>? Respond { get; set; }
        public Func<HttpRequestMessage, Task<HttpResponseMessage>>? RespondAsync { get; set; }
        public Func<Task>? RefreshSession { get; set; }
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

        // Satış servisi gözlemi güncelledi, olay henüz arayüze ulaşmadı.
        public void ObserveWithoutNotification(BankStateObservation next) => CurrentBankState = next;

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

        public BankTransferDecisionActions DecisionActions()
        {
            var detail = Assert.IsType<BankTransferDecisionDrawer>(Stack.Top!.Content);
            var panel = Assert.IsType<StackPanel>(detail.FindName("ActionPanel"));
            return Assert.IsType<BankTransferDecisionActions>(panel.DataContext);
        }

        public BankTransferRevertViewModel RevertActions()
        {
            var detail = Assert.IsType<BankTransferDecisionDrawer>(Stack.Top!.Content);
            var panel = Assert.IsType<StackPanel>(detail.FindName("RevertPanels"));
            return Assert.IsType<BankTransferRevertViewModel>(panel.DataContext);
        }

        public void Run(Action<MainShellViewModel, GelenOdemelerViewModel, BankTransferDecisionViewModel> check,
            IBankStateSource? bankState = null, bool licensed = true, bool selectApproved = false)
        {
            var error = ThemeTestHost.RunOnSta(() =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                var openingDetails = true;
                var handler = new FakeHttpMessageHandler(async (request, ct) =>
                {
                    const string path = "/api/panel/bank-transfers?state=";
                    if (request.Method == HttpMethod.Get && request.RequestUri!.PathAndQuery == path + "awaiting&take=50")
                    {
                        PageReads++;
                        if (FailPageRead) return FakeHttpMessageHandler.Empty(503);
                        return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(new BankTransferPage([Item], null)));
                    }
                    if (request.Method == HttpMethod.Get && request.RequestUri!.PathAndQuery == path + "approved&take=50")
                    {
                        PageReads++;
                        var approved = Item.Decision is "approved" or "closedbyreceipt";
                        if (approved) openingDetails = false;
                        var page = new BankTransferPage(approved ? [Item] : [], null);
                        return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(page));
                    }
                    if (openingDetails && request.Method == HttpMethod.Get && Item.Proposal is { } proposal
                        && request.RequestUri!.PathAndQuery ==
                            $"/api/panel/bank-transfers/{Item.Id:D}/requests?wpfCustomerId={Guid.Parse(proposal.Id):D}")
                    {
                        openingDetails = false;
                        return FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(OpeningRequests ?? Item.Requests));
                    }
                    if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/panel/bank-transfers/customers")
                        SearchToken = ct;
                    if (request.Method == HttpMethod.Post) PostToken = ct;
                    if (RespondAsync is { } respond) return await respond(request).ConfigureAwait(false);
                    return Respond?.Invoke(request) ?? throw new InvalidOperationException("Beklenmeyen banka isteği.");
                });
                using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.invalid") };
                var source = bankState ?? this;
                var scope = Assert.IsType<BankStateObservation>(source.CurrentBankState);
                var auth = new AuthRecord(scope.AccountId, "", "", $"fixture-{Guid.NewGuid():N}", DateTimeOffset.UtcNow.AddHours(1));
                var api = new LicenseApiClient(http, new LicenseTokenStore(), http)
                {
                    GetBankAuthSnapshot = () => (auth, scope.AuthGeneration),
                    StartBankRetry = (generation, send) => generation == scope.AuthGeneration ? send(auth) : null
                };
                if (RefreshSession is { } refresh)
                    api.OnSessionUnauthorized = async (_, _, _) =>
                    {
                        await refresh().ConfigureAwait(false);
                        auth = auth with { Token = Guid.NewGuid().ToString("N") };
                        return auth.Token;
                    };
                using var harness = MainShellTestHarness.Build(drawers: Stack, bankStateSource: source, licensed: licensed,
                    gelenOdemelerFactory: manual => new GelenOdemelerViewModel(manual, () => source.GetBankObservation(), api));
                Harness = harness;
                var opening = harness.Vm.OpenDekontEkleCommand.ExecuteAsync(null);
                var owner = Assert.Single(Stack.Items);
                try
                {
                    var payments = Assert.IsType<GelenOdemelerViewModel>(Assert.IsType<GelenOdemelerDrawer>(owner.Content).DataContext);
                    if (selectApproved)
                        WaitFor(payments.BankTransfers!.SelectLaneAsync(BankTransferLane.Approved));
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
            Assert.True(error is null, error);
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
