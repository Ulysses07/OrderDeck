using FluentAssertions;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.Sync;

namespace OrderDeck.Tests.ViewModels;

public sealed class PrintedLabelsBankPaymentBoundaryTests : IDisposable
{
    private readonly FakeSalesServer _server = new();
    private readonly List<IDisposable> _owned = [];
    private readonly List<string> _settingsFiles = [];

    [Fact]
    public async Task Sakli_banka_seciminde_yalniz_akistan_gelen_bag_odendi_yapar_geri_alma_rozeti_kaldirir()
    {
        var a = SalesPc.New(_server, "PC-A", _owned, _settingsFiles);
        var b = SalesPc.New(_server, "PC-B", _owned, _settingsFiles);
        var pcs = new[] { a, b };
        foreach (var pc in pcs)
        {
            (await pc.TourAsync()).Should().Be(SalesPullOutcome.ModeOff);
            await pc.CompletePaymentHistoryAsync();
        }
        _server.ModeChangedAt = DateTimeOffset.UtcNow;
        _server.Shipping = new FakeSalesServer.ShippingBody(Version: 2, FreeShippingThreshold: 750m, Fee: 60m);
        _server.Mode = 1;
        await PullAsync(pcs);

        var username = Guid.NewGuid().ToString("N");
        var otherSession = a.StartStream();
        var unrelated = a.Sell(otherSession, username, "B1", 120m);
        await a.PrintAsync(unrelated.Id);
        a.EndStream(otherSession);
        await a.BackgroundRoundAsync();
        await a.BackgroundRoundAsync();
        await PullAsync(pcs);
        _server.Session(Guid.Parse(otherSession))!.ReleasedAt.Should().NotBeNull();

        var liveSession = a.StartStream();
        var selected = a.Sell(liveSession, username, "A1", unrelated.Price);
        selected.CustomerId.Should().Be(unrelated.CustomerId);
        await a.PrintAsync(selected.Id);
        await a.BackgroundRoundAsync();
        var selectedId = Guid.Parse(selected.Id);
        _server.Order(selectedId)!.SessionReleasedAt.Should().BeNull();

        // Ordinary delivered request plus a separate bank approval with a stored live pick.
        var now = DateTimeOffset.UtcNow;
        var recordId = Guid.NewGuid();
        var scopeKey = $"session:{liveSession}";
        _server.AddPaymentPrior(new FakeSalesServer.PaymentPrior(recordId, a.Name, [selected.CustomerId], scopeKey,
            selected.Price, selected.Price, now, now, Unconfirmed: false, OrderIds: [selectedId]));
        _server.Bank = new BankCountDto(Enabled: true, Stopped: false, Revertable: true, Awaiting: 0, Unmatched: 0,
            LastBankDataAt: now, StuckCount: 0, ShippingPending: 0, FeedStale: false, WpfScopeVerified: true);
        var accountId = Guid.NewGuid();
        var approval = new BankTransferItem(Guid.NewGuid(), 1, "approved", selected.Price, now,
            IbanMasked: null, Description: null, DescriptionPurged: false, Proposal: null, ManualCustomer: null,
            Layer: null, Candidates: [], AskReasons: [], Requests: null, DismissReason: null, DecidedAt: now,
            ApprovalSource: "bankhuman", ApprovedBy: "owner", PaymentId: Guid.NewGuid(),
            Customer: new BankCustomerRef(selected.CustomerId, null, null), TransactionDeleted: false,
            ShipmentState: "waiting", ShipmentReason: "sessionlive", ShipmentDifference: null);

        var aLive = FollowFeed(a, liveSession);
        var bLive = FollowFeed(b, liveSession);
        var liveViews = new[] { (a, aLive), (b, bLive) };
        var otherViews = pcs.Select(pc => FollowFeed(pc, otherSession)).ToArray();
        await PullAsync(pcs);
        foreach (var pc in pcs)
            await ReadApprovedAsync(pc, accountId, approval);

        var labels = a.LabelRepo.GetByIds([selected.Id]);
        (await a.PaymentFollowUp.PrefetchAsync(liveSession, labels)).Should().BeTrue();
        aLive.Refresh();
        AssertStatus(aLive, selected.Id, PrintedLabelStatus.PaymentRequested, "ödeme istendi");
        aLive.Rows.Single().Label.ShipmentId.Should().BeNull();
        var leaseAmount = a.Lease.ReadAmount(a.Customers.GetPaymentPerson(selected.CustomerId), scopeKey);
        leaseAmount.Stop.Should().BeNull();
        leaseAmount.OrderIds.Should().Equal(selectedId);
        leaseAmount.ProductTotal.Should().Be(approval.Amount);
        bLive.Rows.Should().BeEmpty("the live order has not been released to the second PC");
        foreach (var view in otherViews)
            AssertStatus(view, unrelated.Id, PrintedLabelStatus.None, "");

        // Handover releases the order to PC-B before the bank runner publishes an order-to-shipment link.
        a.EndStream(liveSession);
        await a.BackgroundRoundAsync();
        await a.BackgroundRoundAsync();
        var released = _server.Order(selectedId)!;
        released.SessionReleasedAt.Should().NotBeNull();
        released.Row.ShipmentId.Should().BeNull();
        await PullAsync(pcs);
        foreach (var (pc, view) in liveViews)
        {
            var mirroredLabels = pc.LabelRepo.GetByIds([selected.Id]);
            mirroredLabels.Should().ContainSingle().Which.ShipmentId.Should().BeNull(pc.Name);
            await pc.PaymentFollowUp.PrefetchAsync(liveSession, mirroredLabels);
            view.Refresh();
            AssertStatus(view, selected.Id, PrintedLabelStatus.PaymentRequested, "ödeme istendi");
        }

        // Model the bank runner's output in FakeSalesServer so both SQLite mirrors consume the actual sales feed.
        var shipmentId = Guid.NewGuid();
        _server.SeedShipment(new FakeSalesServer.ShipmentBody(shipmentId, selected.CustomerId, "pending",
            selected.Price, DateTimeOffset.UtcNow, HeldAt: null, ShippedAt: null), derived: true);
        _server.MutateOrder(selectedId, order => order with { ShipmentId = shipmentId });
        await PullAsync(pcs);
        foreach (var (_, view) in liveViews)
        {
            AssertStatus(view, selected.Id, PrintedLabelStatus.Paid, "ödendi");
            view.Rows.Single().Label.ShipmentId.Should().Be(shipmentId.ToString("N"));
        }
        foreach (var view in otherViews)
            AssertStatus(view, unrelated.Id, PrintedLabelStatus.None, "");

        // Replay rollback and the unrelated order's later cancellation through the same feed.
        _server.MutateOrder(selectedId, order => order with { ShipmentId = null });
        _server.MutateOrder(Guid.Parse(unrelated.Id), order => order with { CancelledAt = DateTimeOffset.UtcNow });
        await PullAsync(pcs);
        foreach (var (pc, view) in liveViews)
        {
            var row = view.Rows.Should().ContainSingle().Subject;
            row.Id.Should().Be(selected.Id);
            row.Label.ShipmentId.Should().BeNull();
            row.Status.Should().NotBe(PrintedLabelStatus.Paid);

            // SalesChanged invalidates the remote history cache. The shell refetches it for the open tab.
            (await pc.PaymentFollowUp.PrefetchAsync(liveSession, [row.Label])).Should().BeTrue();
            view.Refresh();
            AssertStatus(view, selected.Id, PrintedLabelStatus.PaymentRequested, "ödeme istendi");
        }
        foreach (var view in otherViews)
            view.Rows.Should().BeEmpty();
    }

    private async Task ReadApprovedAsync(SalesPc pc, Guid accountId, BankTransferItem approval)
    {
        var scope = new BankStateObservation(_server.LicenseId, accountId, 0, pc.Replica, _server.Bank,
            SupportsShipmentSubset: false, approval.OccurredAt);
        var bank = new BankTransfersViewModel(() => scope, (_, lane, _, _) =>
            Task.FromResult(new BankApiResult<BankTransferPage>(
                new BankTransferPage(lane == "approved" ? [approval] : [], null), 200, null)));

        await bank.ActivateAsync();
        await bank.SelectLaneAsync(BankTransferLane.Approved);
        bank.Rows.Should().ContainSingle().Which.Should().BeSameAs(approval);
        bank.Deactivate();
    }

    private static PrintedLabelsViewModel FollowFeed(SalesPc pc, string sessionId)
    {
        var view = new PrintedLabelsViewModel(pc.LabelRepo, pc.PaymentFollowUp.Badges);
        view.Load(sessionId);
        pc.Pull.SalesChanged += (_, _) => view.Refresh();
        return view;
    }

    private static async Task PullAsync(IEnumerable<SalesPc> pcs)
    {
        foreach (var pc in pcs)
            (await pc.SettleAsync()).Should().Be(SalesPullOutcome.CaughtUp, pc.Name);
    }

    private static void AssertStatus(PrintedLabelsViewModel view, string labelId, PrintedLabelStatus status, string text)
    {
        var row = view.Rows.Should().ContainSingle().Subject;
        row.Id.Should().Be(labelId);
        row.Status.Should().Be(status);
        row.StatusText.Should().Be(text);
    }

    public void Dispose()
    {
        _server.Dispose();
        foreach (var item in _owned) item.Dispose();
        foreach (var path in _settingsFiles)
            foreach (var suffix in new[] { "", ".bak", ".tmp" })
                File.Delete(path + suffix);
    }
}
