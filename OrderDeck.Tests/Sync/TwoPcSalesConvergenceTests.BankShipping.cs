using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.Services;
using OrderDeck.App.Services.Sales;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views;
using OrderDeck.App.Views.Drawers;
using OrderDeck.App.Views.Shell;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Sales;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Storage;
using OrderDeck.Tests.App;
using OrderDeck.Tests.TestHelpers;
using static OrderDeck.Tests.App.ShipmentOrderSelectionDrawerTests;

namespace OrderDeck.Tests.Sync;

public sealed partial class TwoPcSalesConvergenceTests
{
    [Fact]
    public async Task Kalp_atisindan_aday_dogrulamasina_ve_secili_baglamaya_iki_pc()
    {
        var (a, b) = await PcsAsync();
        var stream = a.StartStream();
        var username = $"test_{Guid.NewGuid():N}"[..20];
        var selected = a.Sell(stream, username, "A1", 150m);
        var other = a.Sell(stream, username, "B1", 100m);
        await a.PrintAsync(selected.Id, other.Id);
        await SyncAsync(a, b);
        a.EndStream(stream);
        await SyncAsync(a, b);
        var selectedId = G(selected.Id);
        Assert.NotNull(_server.Order(selectedId)!.SessionReleasedAt);
        var version = _server.Order(selectedId)!.Version;
        Assert.Equal((long?)version, b.Row(selected.Id)!.ServerVersion);
        Assert.NotNull(b.Row(other.Id));

        _server.SupportsShipmentSubset = true;
        _server.SupportsManualShipmentCandidateProof = true;
        b.BankAuth = new AuthRecord(Guid.NewGuid(), "", "", $"tok-{Guid.NewGuid():N}", DateTimeOffset.UtcNow.AddHours(1));
        Assert.Equal(SalesStateTourOutcome.Ok, await b.StateService.TourOnceAsync(CancellationToken.None));
        var scope = Assert.IsType<BankStateObservation>(b.StateService.CurrentBankState);
        Assert.True(scope.SupportsShipmentSubset);
        Assert.True(scope.SupportsManualShipmentCandidateProof);
        Assert.Equal(b.Replica, scope.ReplicaId);
        var before = _server.CommandCalls.Count;
        var drawers = new DekontShipmentCommandTests.Drawers
        {
            SelectOrders = list =>
            {
                var rows = list.Groups.SelectMany(g => g.Products).ToList();
                foreach (var row in rows) row.IsSelected = row.Order.Id == selectedId;
                return list.TrySubmit(list.AllowedDecisions.Single());
            },
        };
        var vm = new DekontEkleViewModel(b.Customers, b.Sessions,
            new PaymentMatcherService(b.LabelRepo, b.Shipping), b.Shipments, b.Shipping,
            NullLogger<DekontEkleViewModel>.Instance, drawers: drawers, editor: b.Editor, labelRepository: b.LabelRepo)
        {
            AmountText = "310", CustomerPlatform = "tiktok", CustomerUsername = username,
        };

        Assert.True(await vm.SaveAsync());
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.ShipmentWarning);
        var proof = Assert.Single(_server.ManualCandidateCalls);
        Assert.Equal(_server.LicenseId, proof.LicenseId);
        Assert.Equal(b.Replica, proof.ReplicaId);
        Assert.Equal(selected.CustomerId, proof.CustomerId);
        Assert.False(proof.HasQuery);
        var selection = Assert.Single(drawers.Selections);
        Assert.Equal("Ödenmemişlerin hepsi bu yayında", selection.PreMarkNotice);
        var products = Assert.Single(selection.Groups).Products;
        Assert.Equal(2, products.Count);
        Assert.Equal(version, Assert.Single(products, row => row.IsSelected).Order.Version);
        var call = Assert.Single(_server.CommandCalls.Skip(before));
        Assert.Equal(_server.LicenseId, call.LicenseId);
        Assert.Equal("attach-shipment", call.Command.Kind);
        Assert.Equal(b.Replica, call.Command.ReplicaId);
        Assert.True(call.Command.Payload!.Value.GetProperty("subset").GetBoolean());
        Assert.Equal(new FakeSalesServer.ExpectedBody(selectedId, version), Assert.Single(call.Command.Expected!));

        var file = Assert.IsType<Guid>(_server.Order(selectedId)!.Row.ShipmentId);
        Assert.Null(_server.Order(G(other.Id))!.Row.ShipmentId);
        Assert.Equal(N(file), b.Row(selected.Id)!.ShipmentId);
        Assert.Null(a.Row(selected.Id)!.ShipmentId);
        await AssertConvergedAsync(a, b);
        foreach (var pc in new[] { a, b })
        {
            Assert.Equal(N(file), pc.Row(selected.Id)!.ShipmentId);
            Assert.Null(pc.Row(other.Id)!.ShipmentId);
            Assert.Equal(150m, pc.ShipmentRepo.GetById(N(file))!.CumulativeAmount);
            Assert.Equal(0, pc.Scalar<int>("SELECT COUNT(*) FROM Payment"));
        }
        Assert.Single(_server.CommandCalls.Skip(before));
        Assert.Empty(_server.Faults);
    }

    [Theory]
    [InlineData("orderschanged", "Kargo beklesin", "hold", ShipmentStatus.Held)]
    [InlineData("shortage", "Alıcı Ödemeli", "recipient-pays", ShipmentStatus.RecipientPays)]
    [InlineData("shortage", "Kargo Beklesin", "hold", ShipmentStatus.Held)]
    [InlineData("threshold", "Evet, Kargolansın", "ship-now", ShipmentStatus.Shipped)]
    [InlineData("threshold", "Beklemeye Devam", "hold", ShipmentStatus.Held)]
    public async Task BankaKargo_GercekKarttanDecideVeIkinciPcye_STA(
        string reason, string button, string decision, ShipmentStatus expectedStatus)
    {
        var selectable = reason == "orderschanged";
        var now = DateTimeOffset.UtcNow;
        _server.SupportsShipmentSubset = true;
        _server.Bank = new BankCountDto(true, false, true, 0, 0, now, 0, 1, false, true);
        var (a, b) = await PcsAsync();
        var session = a.StartStream();
        var username = Guid.NewGuid().ToString("N");
        var target = a.Sell(session, username, "A1", selectable ? 190m : 1200m);
        var other = a.Sell(session, username, "B1", 100m);
        await a.PrintAsync(target.Id, other.Id);
        await SyncAsync(a, b);
        a.EndStream(session);
        await SyncAsync(a, b);
        var targetId = G(target.Id);
        var otherId = G(other.Id);
        Assert.NotNull(_server.Order(targetId)!.SessionReleasedAt);
        Assert.Equal(1, b.StateService.LastState!.Bank!.ShippingPending);
        var fileId = Guid.NewGuid();
        var replica = a.Replica;
        var customer = new BankCustomerRef(target.CustomerId, username, "tiktok");
        var file = new FakeSalesServer.ShipmentBody(fileId, customer.Id, "pending", target.Price, now, null, null);
        if (!selectable)
        {
            // Önceden bağlanan dosya için sunucunun sürümü adımınkinden farklı.
            _server.SeedShipment(file with { CumulativeAmount = 0m }, replica, derived: true);
            _server.MutateOrder(targetId, row => row with { ShipmentId = fileId });
            _server.MutateShipment(fileId, _ => file);
            await SyncAsync(a, b);
        }

        var account = Guid.NewGuid();
        var state = new SalesSyncStateService(a.Api, a.Envelope, a.Identity, a.State, a.LicenseProvider,
            () => a.Settings, NullLogger<SalesSyncStateService>.Instance, () => (account, 1L));
        Assert.Equal(SalesStateTourOutcome.Ok, await state.TourOnceAsync(CancellationToken.None));
        var source = new SalesSyncBankStateSource(state);
        var scope = Assert.IsType<BankStateObservation>(source.CurrentBankState);
        Assert.True(a.Shipping.Current().LicenseWide);
        var step = new ShippingStepItemDto(Guid.NewGuid(), 3, selectable ? "needsdecision" : "boundneedsdecision",
            reason, null, Guid.NewGuid(), reason == "shortage" ? 1000m : selectable ? 260m : 1200m, customer,
            selectable ? null : new(fileId, _server.Shipment(fileId)!.Version, file.Status, file.CumulativeAmount),
            1, false, selectable, reason == "threshold" ? ["ship-now", "hold"] : ["normal", "hold", "recipient-pays"],
            reason == "shortage" ? 200m : null, selectable ? 0m : file.CumulativeAmount, now);
        const string bank = "/api/panel/bank-transfers";
        var path = $"{bank}/shipping-steps/{step.Id:D}";
        var posts = new List<JsonElement>();
        var sentPools = new List<decimal>();
        var candidateReads = 0;
        var applied = false;
        var firstVersion = _server.Order(otherId)!.Version;
        var targetVersion = _server.Order(targetId)!.Version;

        ShippingCandidateDto Candidate(Guid id)
        {
            var order = _server.Order(id)!;
            return new(id, order.Version, customer.Id, "tiktok", order.Row.Code, order.Row.Price,
                G(session), false, id == otherId, false, false, false, false);
        }

        static HttpResponseMessage Ok(object body) =>
            FakeHttpMessageHandler.Json(200, JsonSerializer.Serialize(body, JsonSerializerOptions.Web));

        using var http = new HttpClient(new FakeHttpMessageHandler(async request =>
        {
            var route = request.RequestUri!.PathAndQuery;
            if (request.Method == HttpMethod.Get && route == bank + "?state=awaiting&take=50")
                return Ok(new BankTransferPage([], null));
            if (request.Method == HttpMethod.Get && route == bank + "/shipping-steps?state=pending")
                return Ok(new ShippingStepListDto(applied ? [] : [step]));
            if (request.Method == HttpMethod.Get && route == path + "/candidates")
            {
                candidateReads++;
                // Adaylar, liste satırından daha yeni. Bayat yanıttan sonra da ön işaret geliyor.
                var orders = new[] { Candidate(otherId), Candidate(targetId) };
                return Ok(new ShippingCandidatesDto(step.Version + 1, reason, step.Amount, new(750m, 60m, false),
                    [new(G(session), now, false, orders.Length, orders.Sum(order => order.Price))], orders,
                    new("request", [otherId]), null, null, null));
            }
            if (request.Method != HttpMethod.Post || route != path + "/decide")
                return FakeHttpMessageHandler.Empty(404);

            var body = await JsonSerializer.DeserializeAsync<JsonElement>(
                await request.Content!.ReadAsStreamAsync().ConfigureAwait(false)).ConfigureAwait(false);
            posts.Add(body);
            var sent = body.Deserialize<ShippingDecideRequest>(JsonSerializerOptions.Web)!;
            if (selectable && posts.Count == 1)
            {
                _server.MutateOrder(targetId, row => row with { Price = 200m, PriceCorrectedAt = now });
                step = step with { Version = 5 };
                return FakeHttpMessageHandler.Problem(409, "stale");
            }

            // Yalnız kabul edilen POST'un seçimini ve kararını satış akışına yaz.
            if (selectable)
            {
                if (sent.OrderIds is not [{ Id: { } id }]) return FakeHttpMessageHandler.Problem(400, "invalid-request");
                _server.SeedShipment(file with { CumulativeAmount = _server.Order(id)!.Row.Price }, replica, derived: true);
                _server.MutateOrder(id, row => row with { ShipmentId = fileId });
            }
            _server.MutateShipment(fileId, row => sent.Decision switch
            {
                "hold" => row with { Status = "held", HeldAt = now },
                "recipient-pays" => row with { Status = "recipientpays" },
                "ship-now" => row with { Status = "shipped", ShippedAt = now },
                _ => row
            });
            applied = true;
            _server.Bank = _server.Bank! with { ShippingPending = 0 };
            var updated = _server.Shipment(fileId)!;
            return Ok(new ShippingDecideResultDto("bound", null, sent.StepVersion!.Value + 1, false, false,
                fileId, updated.Version, updated.Row.Status == "held" ? updated.Row.CumulativeAmount : 0m,
                customer.Id, sent.Decision, selectable ? 0m : null,
                sent.Decision == "ship-now" ? updated.Row.CumulativeAmount : null));
        })) { BaseAddress = new Uri("https://example.invalid") };
        var auth = new AuthRecord(account, "", "", $"fixture-{Guid.NewGuid():N}", now.AddHours(1));
        var api = new LicenseApiClient(http, new LicenseTokenStore(), http)
        {
            GetBankAuthSnapshot = () => (auth, scope.AuthGeneration),
            StartBankRetry = (generation, send) => generation == scope.AuthGeneration ? send(auth) : null
        };
        var effects = new BankShippingDecisionEffects(source, a.Customers, (_, pool, _) =>
        {
            sentPools.Add(pool);
            return PaymentRequestResult.Opened;
        });

        WithShell((window, stack, _) =>
        {
            var shell = Assert.IsType<MainShellView>(window.Content);
            var shellVm = Assert.IsType<MainShellViewModel>(shell.DataContext);
            ThemeTestHost.Pump();
            window.UpdateLayout();
            Assert.InRange(shell.ActualWidth, 959d, 961d);
            Assert.True(shellVm.IsCompact);
            Invoke(Assert.Single(Descendants<Button>(shell),
                candidate => ReferenceEquals(candidate.Command, shellVm.OpenDekontEkleCommand)));
            Assert.True(WpfWait.Until(() => stack.Top?.Content is GelenOdemelerDrawer));
            var payments = Assert.IsType<GelenOdemelerDrawer>(stack.Top!.Content);
            var shipping = Assert.IsType<GelenOdemelerViewModel>(payments.DataContext).BankTransfers!.ShippingSteps!;
            Assert.True(WpfWait.Until(() => shipping.Rows.Count == 1));
            var decide = FindButton(payments, "Karar ver");
            Assert.Equal(400d, Assert.Single(Descendants<DrawerHost>(shell)).ActualWidth, 1);
            if (reason == "shortage")
                Assert.Contains(Descendants<TextBlock>(payments), text => text.IsVisible && text.Text == "Ödeme eksik");
            Invoke(decide);
            Assert.True(WpfWait.Until(() => stack.Items.Count == 2));
            var drawer = Assert.IsAssignableFrom<UserControl>(stack.Top!.Content);
            if (selectable)
            {
                var selector = Assert.IsType<ShipmentOrderSelectionDrawer>(drawer);
                Invoke(FindButton(selector, "Normal"));
                Assert.True(WpfWait.Until(() => selector.DataContext is ShipmentOrderSelectionViewModel { IsStale: true }));
                Assert.Equal("Bilgi değişti, yenilendi", shipping.Notice);
                Assert.Equal(2, candidateReads);
                AssertChoice(Assert.Single(posts), "normal", 4, otherId, firstVersion);
                Assert.Empty(_server.AllShipments());
                var submit = FindButton(selector, button);
                Assert.Contains(Descendants<TextBlock>(selector),
                    text => text.IsVisible && text.Text == "Bilgi değişti, yenilendi");
                Assert.False(submit.IsEnabled);
                var checks = Descendants<CheckBox>(selector).ToArray();
                Assert.Equal(2, checks.Length);
                Assert.All(checks, check => Assert.False(check.IsChecked));
                var chosen = Assert.Single(checks, check => ((ShipmentOrderSelectionRow)check.DataContext).Order.Id == targetId);
                ((IToggleProvider)new CheckBoxAutomationPeer(chosen).GetPattern(PatternInterface.Toggle)!).Toggle();
                Assert.True(WpfWait.Until(() => submit.IsEnabled));
                Assert.Single(posts);
                Invoke(submit);
            }
            else
            {
                var submit = FindButton(drawer, button);
                if (reason == "threshold")
                {
                    var threshold = Assert.IsType<ShipmentThresholdDrawer>(drawer);
                    var vm = Assert.IsType<ShipmentThresholdDialogViewModel>(threshold.DataContext);
                    Assert.Equal("750,00 TL", vm.ThresholdText);
                    Assert.Equal("60,00 TL", vm.FeeText);
                    Assert.Equal("1.200,00 TL", vm.CumulativeAmountText);
                }
                else
                {
                    var directive = Assert.IsType<ShipmentDirectiveDrawer>(drawer);
                    var texts = Descendants<TextBlock>(directive).Where(text => text.IsVisible).Select(text => text.Text).ToArray();
                    Assert.Contains("Ödeme eksik", texts);
                    Assert.Contains("Kalan borç", texts);
                }
                Invoke(submit);
            }
            Assert.True(WpfWait.Until(() => !shipping.IsDecisionActive && ReferenceEquals(stack.Top?.Content, payments)));
            Assert.Equal("Kargo kararı uygulandı.", shipping.Notice);
            Assert.Empty(shipping.Rows);
            Assert.Null(shellVm.SalesPushWarning);
            Assert.True(stack.CloseTop());
            Assert.True(WpfWait.Until(() => !shellVm.OpenDekontEkleCommand.IsRunning));
        }, (stack, pages) =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            return MainShellTestHarness.Build(drawers: stack, pages: pages, bankStateSource: source,
                gelenOdemelerFactory: manual => new GelenOdemelerViewModel(manual, () => source.CurrentBankState,
                    api, a.Shipping, effects));
        });

        if (selectable)
        {
            Assert.Equal(2, posts.Count);
            AssertChoice(posts[1], decision, 6, targetId, targetVersion + 1);
            Assert.NotEqual(posts[0].GetProperty("requestId").GetGuid(), posts[1].GetProperty("requestId").GetGuid());
            Assert.Null(b.Row(target.Id)!.ShipmentId);
        }
        else
        {
            Assert.Equal(0, candidateReads);
            var sent = Assert.Single(posts);
            Assert.Equal(decision, sent.GetProperty("decision").GetString());
            Assert.Equal(step.Version, sent.GetProperty("stepVersion").GetInt32());
            Assert.Equal(step.Shipment!.Version, sent.GetProperty("shipmentVersion").GetInt32());
            Assert.False(sent.TryGetProperty("orderIds", out _));
            Assert.NotEqual(Guid.Empty, sent.GetProperty("requestId").GetGuid());
            Assert.Equal(ShipmentStatus.Pending, b.ShipmentRepo.GetById(N(fileId))!.Status);
        }
        if (decision == "ship-now") Assert.Equal(target.Price, Assert.Single(sentPools));
        else Assert.Empty(sentPools);
        Assert.Equal(decision == "recipient-pays", a.Customers.GetPaymentPerson(customer.Id).RecipientPaysActive);

        Assert.Equal(SalesPullOutcome.CaughtUp, await b.SettleAsync());
        Assert.Equal(0, b.StateService.LastState!.Bank!.ShippingPending);
        Assert.Equal(N(fileId), b.Row(target.Id)!.ShipmentId);
        if (selectable) Assert.Equal(200m, b.Row(target.Id)!.Price);
        Assert.Null(b.Row(other.Id)!.ShipmentId);
        Assert.Equal(expectedStatus, b.ShipmentRepo.GetById(N(fileId))!.Status);
        await AssertConvergedAsync(a, b);
    }

    private static void AssertChoice(JsonElement sent, string decision, int stepVersion, Guid id, int version)
    {
        Assert.Equal(decision, sent.GetProperty("decision").GetString());
        Assert.NotEqual(Guid.Empty, sent.GetProperty("requestId").GetGuid());
        Assert.Equal(stepVersion, sent.GetProperty("stepVersion").GetInt32());
        Assert.False(sent.TryGetProperty("shipmentVersion", out _));
        var order = Assert.Single(sent.GetProperty("orderIds").EnumerateArray());
        Assert.Equal(id, order.GetProperty("id").GetGuid());
        Assert.Equal(version, order.GetProperty("version").GetInt32());
    }

    private static Button FindButton(FrameworkElement root, string label)
    {
        ThemeTestHost.Pump();
        root.UpdateLayout();
        return Assert.Single(Descendants<Button>(root), b => b.IsVisible && Equals(b.Content, label));
    }

    private static void Invoke(Button button)
    {
        Assert.True(button.IsVisible && button.IsEnabled);
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
    }
}
