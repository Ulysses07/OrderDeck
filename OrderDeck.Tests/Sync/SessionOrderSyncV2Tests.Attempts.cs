using System.Text.Json;
using FluentAssertions;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.LicenseServer.Services.Returns;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.Sync;

public sealed partial class SessionOrderSyncV2Tests
{
    private static decimal Credit(FakeSalesServer.OrderBody row) =>
        ReturnPricing.EligibleAmount(new()
        {
            Price = row.Price,
            PaidPrice = row.PaidPrice,
            PriceCorrectedAt = row.PriceCorrectedAt,
            CancelledAt = row.CancelledAt,
            ShipmentId = row.ShipmentId,
            IsTentativeBackup = row.IsTentativeBackup,
        });

    private int ConflictCount(string id) =>
        Scalar<int>("SELECT COUNT(*) FROM SalesConflictLog WHERE LabelId=@id", new { id });

    private FakeSalesServer.OrderBody LastOrder() =>
        _server.Calls(FakeSalesServer.OrdersSync).Last().Orders.Orders!.Single();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Attempt_ResendIsIdenticalDespiteLocalEdits(bool undo)
    {
        var id = AddLabel(1000m, printedAt: 100);
        await _svc.SyncOnceAsync();
        if (undo)
        {
            _labels.MarkCancelled([id], 110, "customer");
            await _svc.SyncOnceAsync();
            _labels.Uncancel([id]);
        }
        else _labels.UpdatePrice(id, 950m);
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        var first = OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), id);
        if (undo) first.GetProperty("undoOperationId").GetGuid().Should().NotBeEmpty();

        _labels.UpdatePrice(id, 900m);
        _labels.MarkCancelled([id], 125, "customer");
        _labels.Uncancel([id]);
        await _svc.SyncOnceAsync();
        OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), id).GetRawText().Should().Be(first.GetRawText());
        var resolved = _server.Order(Guid.Parse(id))!;
        Local(id).SyncedAt.Should().BeNull();
        await _svc.SyncOnceAsync();
        LastOrder().BaseVersion.Should().Be(resolved.Version);
        LastOrder().Price.Should().Be(900m);
        Local(id).SyncedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task SecondUncancel_KeepsUnresolvedOperationId()
    {
        var (files, _, id) = await DamgaliIptalOffAsync();
        _labels.Uncancel([id]);
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        var first = LastOrder();
        first.UndoOperationId.Should().NotBeNull();
        _labels.MarkCancelled([id], 130, "customer");
        _labels.Uncancel([id]);
        _labels.MarkCancelled([id], 135, "customer");
        await _svc.SyncOnceAsync();
        LastOrder().Should().Be(first);
        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(files))(default);
        AssertRecancelled(id, 135);
    }

    private void AssertRecancelled(string id, long at)
    {
        _server.Order(Guid.Parse(id))!.Row.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(at));
        _labels.GetById(id)!.CancelledAt.Should().Be(at);
        Local(id).SyncedAt.Should().NotBeNull();
        ConflictCount(id).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShippedFileUndo_LostResponse_Recancel_ZeroCredit(bool withFile)
    {
        var id = AddLabel(1000m, printedAt: 100);
        var order = Guid.Parse(id);
        var files = new ShipmentRepository(_db);
        if (withFile)
        {
            var file = Guid.NewGuid().ToString("N");
            files.Insert(new Shipment(file, _customerId, ShipmentStatus.Shipped, 100, 110, 120, 1000m));
            Sql("UPDATE Label SET ShipmentId=@file WHERE Id=@id", new { file, id });
        }
        await _svc.SyncOnceAsync();
        if (withFile) await ShipmentSender(files).SyncOnceAsync();
        await OtherCancellationAsync(order, "cancel");
        var cancelled = _server.Order(order)!;
        _labels.MarkCancelled([id], cancelled.Row.CancelledAt!.Value.ToUnixTimeSeconds(), "customer");
        _labels.MarkSyncedBatch([new LabelPushAck(id, Local(id).Revision, cancelled.Version)], 125, _server.LicenseId);
        _server.Mode = 0;
        _labels.Uncancel([id]);
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        var first = LastOrder();
        _server.Order(order)!.Row.CancelledAt.Should().BeNull();
        _labels.MarkCancelled([id], 150, "customer");
        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(files))(default);
        Credit(_server.Order(order)!.Row).Should().Be(0m);
        first.UndoOperationId.Should().NotBeNull();
        AssertRecancelled(id, 150);
    }

    [Fact]
    public async Task StampedRemotePrice_BeatsQueuedLocalPrice()
    {
        var (files, file, id) = await ActiveHeldAsync();
        var order = Guid.Parse(id);
        _labels.MarkCancelled([id], 115, "customer");
        _labels.Uncancel([id]);
        int stampVersion;
        var hold = _server.Hold(FakeSalesServer.OrdersSync);
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        var flight = _svc.SyncOnceAsync();
        try
        {
            await hold.Arrived.WaitAsync(TestPatience.Upper);
            using (var write = DbWrite.Begin(_db))
            {
                _labels.UpdatePriceForCorrection(id, 1000m, true, false, false, 900m, 125, write).Should().Be(1);
                write.Commit();
            }
            AcilistaHeld(file, 1000m);
            await RemotePriceAsync(order, 800m);
            stampVersion = _server.Order(order)!.Version;
        }
        finally { hold.Release(); }
        await flight;
        var stamped = _server.Order(order)!;
        stamped.PriceSetAt.Should().NotBeNull();
        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(files))(default);
        _server.Order(order)!.Row.Price.Should().Be(800m);
        _labels.GetById(id)!.Price.Should().Be(800m);
        _server.Calls(FakeSalesServer.OrdersSync).SelectMany(c => c.Orders.Orders!)
            .Should().NotContain(o => o.Price == 900m && o.BaseVersion >= stampVersion);
        ConflictCount(id).Should().Be(1);
        var reason = Scalar<string>("SELECT Reason FROM SalesConflictLog WHERE LabelId=@id", new { id });
        reason.Should().Contain("unit-stamped").And.Contain("units=price")
            .And.Contain($"price@{stamped.PriceSetAt!.Value.UtcTicks}")
            .And.Contain($"current={stamped.Version}");
        Local(id).SyncedAt.Should().NotBeNull();
    }

    private Task RemotePriceAsync(Guid order, decimal newPrice) =>
        OtherCommandAsync(order, "set-code-price", JsonSerializer.SerializeToElement(new
        {
            sessionId = Guid.Parse(_sessionId), alsoSelectedIds = new[] { order }, newPrice,
        }));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostIgnoredResponse_UsesCurrentVersionAndValues(bool sameAgain)
    {
        var (_, file, id) = await ActiveHeldAsync();
        var order = Guid.Parse(id);
        _labels.MarkCancelled([id], 115, "customer");
        _labels.Uncancel([id]);
        AcilistaHeld(file, 1000m);
        if (sameAgain) await OtherCancellationAsync(order, "cancel");
        else await RemotePriceAsync(order, 800m);
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        var receiptVersion = _server.Order(order)!.Version;

        if (sameAgain)
        {
            _labels.MarkCancelled([id], 150, "customer");
            await OtherCancellationAsync(order, "uncancel");
        }
        else
        {
            _labels.UpdatePrice(id, 900m);
            await RemotePriceAsync(order, 700m);
        }
        var current = _server.Order(order)!.Version;
        current.Should().BeGreaterThan(receiptVersion);
        await _svc.SyncOnceAsync();
        Local(id).ServerVersion.Should().Be(current);
        if (sameAgain)
        {
            Local(id).SyncedAt.Should().BeNull();
            await _svc.SyncOnceAsync();
            LastOrder().BaseVersion.Should().Be(current);
            AssertRecancelled(id, 150);
        }
        else
        {
            Local(id).SyncedAt.Should().NotBeNull();
            _labels.GetById(id)!.Price.Should().Be(700m);
            ConflictCount(id).Should().Be(1);
        }
    }

    [Fact]
    public async Task PartialV2Response_MissingItemKeepsItsAttempt()
    {
        var first = AddLabel();
        var missing = AddLabel(1000m);
        _server.EnqueueJson(FakeSalesServer.OrdersSync, 200, JsonSerializer.Serialize(
            new[] { new { id = Guid.Parse(first), version = 0, status = "applied" } }));
        await _svc.SyncOnceAsync();
        Local(first).SyncedAt.Should().NotBeNull();
        Local(missing).SyncedAt.Should().BeNull();
        _labels.UpdatePrice(missing, 900m);
        await _svc.SyncOnceAsync();
        LastOrder().Price.Should().Be(1000m);
        await _svc.SyncOnceAsync();
        LastOrder().Price.Should().Be(900m);
        Local(missing).SyncedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task QueuedEdit_OnAcceptedUnit_SurvivesWithNewBase()
    {
        var (_, file, id) = await ActiveHeldAsync();
        var order = Guid.Parse(id);
        _labels.UpdatePrice(id, 950m);
        AcilistaHeld(file, 1000m);
        await RemotePriceAsync(order, 800m);
        _server.DuringPush = endpoint =>
        {
            if (endpoint == FakeSalesServer.OrdersSync) _labels.MarkCancelled([id], 130, "customer");
        };
        await _svc.SyncOnceAsync();
        _server.DuringPush = null;
        var current = _server.Order(order)!;
        Local(id).ServerVersion.Should().Be(current.Version);
        Local(id).SyncedAt.Should().BeNull();
        _labels.GetById(id)!.Price.Should().Be(800m);
        await _svc.SyncOnceAsync();
        LastOrder().BaseVersion.Should().Be(current.Version);
        LastOrder().Price.Should().Be(800m);
        _server.Order(order)!.Row.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(130));
        ConflictCount(id).Should().Be(1);
    }

    [Fact]
    public async Task StampedCancellation_ConfirmsStockWhileLocalPriceIsQueued()
    {
        var id = AddLabel(1000m, printedAt: 100);
        var product = Guid.NewGuid().ToString("N");
        Sql("UPDATE Label SET ProductId=@product WHERE Id=@id", new { id, product });
        await _svc.SyncOnceAsync();
        // İlk satışın stok düşümü replikada. Başka kopya iptal ederken bu
        // kopya önceki fiyatını gönderiyor ve ardından bir fiyat daha giriyor.
        Sql("UPDATE Label SET StockWaitLicenseId=NULL WHERE Id=@id", new { id });
        _clock.Now += 30;
        _labels.UpdatePrice(id, 950m);
        await OtherCancellationAsync(Guid.Parse(id), "cancel");
        _server.Mode = 0;
        _server.DuringPush = endpoint =>
        {
            if (endpoint == FakeSalesServer.OrdersSync) _labels.UpdatePrice(id, 900m);
        };
        await _svc.SyncOnceAsync();
        _server.DuringPush = null;
        _labels.GetById(id)!.CancelledAt.Should().NotBeNull();
        Local(id).SyncedAt.Should().BeNull();
        Local(id).StockSyncedAt.Should().Be(_clock.Now);
        Scalar<int>("SELECT StockInReplica FROM Label WHERE Id=@id", new { id }).Should().Be(1);
        Scalar<string>("SELECT StockWaitLicenseId FROM Label WHERE Id=@id", new { id })
            .Should().Be(_server.LicenseId.ToString("N"));
        var acknowledged = _clock.Now;
        _clock.Now += 30;
        await _svc.SyncOnceAsync();
        Local(id).SyncedAt.Should().Be(_clock.Now);
        Local(id).StockSyncedAt.Should().Be(acknowledged);
        LastOrder().Price.Should().Be(900m);
        LastOrder().CancelledAt.Should().NotBeNull();
        ConflictCount(id).Should().Be(1);
    }

    [Fact]
    public Task XImage_InFlightRecancel_NotLost() => RecancelAgainstXAsync(lose: false);

    [Fact]
    public Task XImage_LostUndoResponse_ResendAdoptsVersion() => RecancelAgainstXAsync(lose: true);

    private async Task RecancelAgainstXAsync(bool lose)
    {
        var (files, _, id) = await DamgaliIptalOffAsync();
        _server.OrdersResponse = FakeSalesServer.PushResponseKind.V2BeforeReturns;
        var start = _server.Calls(FakeSalesServer.OrdersSync).Count;
        var version = _server.Order(Guid.Parse(id))!.Version;
        _labels.Uncancel([id]);
        if (lose) _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        _server.DuringPush = endpoint =>
        {
            if (endpoint == FakeSalesServer.OrdersSync) _labels.MarkCancelled([id], 150, "customer");
        };
        await _svc.SyncOnceAsync();
        _server.DuringPush = null;
        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(files))(default);
        var sent = _server.Calls(FakeSalesServer.OrdersSync).Skip(start).Select(c => c.Orders.Orders!.Single()).ToArray();
        sent.Count(o => o.CancelledAt is null).Should().Be(lose ? 2 : 1);
        sent[^1].BaseVersion.Should().Be(version + (lose ? 2 : 1));
        AssertRecancelled(id, 150);
    }

    private async Task<(ShipmentRepository Files, string File, string Id)> ActiveHeldAsync()
    {
        var file = Guid.NewGuid().ToString("N");
        var files = new ShipmentRepository(_db);
        files.Insert(new Shipment(file, _customerId, ShipmentStatus.Held, 100, 110, null, 1000m, SyncedAt: 120));
        var id = AddLabel(1000m, printedAt: 100);
        Sql("UPDATE Label SET ShipmentId=@file WHERE Id=@id", new { file, id });
        await _svc.SyncOnceAsync();
        return (files, file, id);
    }

    [Fact]
    public async Task Shipped_WaitsForPriceCorrectionBeyondBatchLimit()
    {
        var (files, file, id) = await ActiveHeldAsync();
        var other = AddLabel(100m, printedAt: 100);
        Sql("UPDATE Label SET ShipmentId=@file WHERE Id=@other", new { file, other });
        await _svc.SyncOnceAsync();
        _addedAt -= 1000;
        for (var i = 0; i < 101; i++) AddLabel();
        Duzelt(id);
        files.Update(files.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140, CumulativeAmount = 900m });
        _labels.MarkCancelled([other], 150, "customer");
        AcilistaHeld(file, 1100m);
        var start = _server.PushCalls.Count;
        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(files))(default);

        var calls = _server.PushCalls.Skip(start).ToArray();
        calls.Select(c => c.Endpoint).Should().Equal(FakeSalesServer.OrdersSync, FakeSalesServer.OrdersSync,
            FakeSalesServer.ShipmentsSync, FakeSalesServer.OrdersSync);
        calls[0].Orders.Orders.Should().HaveCount(100);
        calls[1].Orders.Orders!.Select(o => o.Price).Should().Equal(100m, 800m);
        _server.Shipment(Guid.Parse(file))!.Row.CumulativeAmount.Should().Be(900m);
        var saved = _server.Order(Guid.Parse(id))!.Row;
        saved.Price.Should().Be(800m);
        Credit(saved).Should().Be(800m);
        Credit(_server.Order(Guid.Parse(other))!.Row).Should().Be(0m);
        _labels.HasUnsynced().Should().BeFalse();
    }

    [Fact]
    public async Task Shipped_TimerPathInOpeningWindow_Waits()
    {
        var (files, file, id) = await ActiveHeldAsync();
        files.Update(files.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        Duzelt(id);
        AcilistaHeld(file, 1000m);
        var sender = ShipmentSender(files);
        (await sender.SyncOnceAsync()).Pushed.Should().Be(0);
        _server.Calls(FakeSalesServer.ShipmentsSync).Should().BeEmpty();
        await _svc.SyncOnceAsync();
        (await sender.SyncOnceAsync()).Pushed.Should().Be(1);
        _server.Shipment(Guid.Parse(file))!.Row.CumulativeAmount.Should().Be(800m);
    }

    [Fact]
    public async Task Shipped_PreShipmentCancelWithQueuedPrice_GoesBeforeShipment()
    {
        var (files, file, id) = await ActiveHeldAsync();
        _labels.UpdatePrice(id, 950m);
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        _labels.UpdatePrice(id, 900m);
        _labels.MarkCancelled([id], 140, "customer");
        files.Update(files.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        await _svc.SyncOnceAsync();
        files.GetUnsynced().Should().BeEmpty();
        await _svc.SyncOnceAsync();
        LastOrder().Price.Should().Be(900m);
        LastOrder().CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(140));
        OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), id)
            .GetProperty("cancelledBeforeShipment").GetBoolean().Should().BeTrue();
        files.GetUnsynced().Should().ContainSingle();
    }

    [Fact]
    public async Task ConfirmBackup_AfterAdoptingPanelCancellation_DoesNotInventUndo()
    {
        var (files, file, _) = await ActiveHeldAsync();
        var id = AddLabel(100m);
        var order = Guid.Parse(id);
        Sql("UPDATE Label SET ShipmentId=@file, IsTentativeBackup=1 WHERE Id=@id", new { id, file });
        await _svc.SyncOnceAsync();

        _labels.UpdatePrice(id, 90m);
        files.Update(files.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = _clock.Now });
        await OtherCancellationAsync(order, "cancel");
        _server.Mode = 0;
        var cancelled = _server.Order(order)!.Row.CancelledAt!.Value;
        await _svc.SyncOnceAsync();
        Local(id).SyncedAt.Should().NotBeNull();
        _labels.GetById(id)!.CancelledAt.Should().Be(cancelled.ToUnixTimeSeconds());

        // Yalnız yedek birimi değişiyor. Stok onayının sıfırlanması, daha
        // önce benimsenmiş iptali eski kuyruğun bekleyen iptaline çeviremez.
        _labels.ConfirmTentativeBackups([id]);
        files.GetUnsynced().Should().BeEmpty();
        await _svc.SyncOnceAsync();
        var item = LastOrder();
        item.ReplayUndo.Should().BeFalse();
        item.UndoOperationId.Should().BeNull();
        item.IsTentativeBackup.Should().BeFalse();
        item.CancelledAt.Should().Be(cancelled);
        _server.Order(order)!.Row.CancelledAt.Should().Be(cancelled);
        Credit(_server.Order(order)!.Row).Should().Be(0m);
        files.GetUnsynced().Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KnownCancellation_RequeuedByBackfillOrTrigger_DoesNotInventUndo(bool backfill)
    {
        var (files, file, _) = await ActiveHeldAsync();
        var id = AddLabel(100m);
        var order = Guid.Parse(id);
        Sql("UPDATE Label SET ShipmentId=@file, IsTentativeBackup=@tentative WHERE Id=@id",
            new { id, file, tentative = !backfill });
        await _svc.SyncOnceAsync();
        _labels.UpdatePrice(id, 90m);
        files.Update(files.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = _clock.Now });
        await OtherCancellationAsync(order, "cancel");
        _server.Mode = 0;
        var cancelled = _server.Order(order)!.Row.CancelledAt!.Value;
        cancelled.ToUnixTimeSeconds().Should().BeGreaterThan(_clock.Now);
        await _svc.SyncOnceAsync();
        Local(id).StockSyncedAt.Should().NotBeNull();
        _labels.GetById(id)!.CancelledAt.Should().Be(cancelled.ToUnixTimeSeconds());

        if (backfill)
        {
            // Yalnız yedek ayrıştı. Sunucunun bildiği iptalde değişiklik yok.
            _server.MutateOrder(order, o => o with { IsTentativeBackup = true });
            var repo = new SalesBackfillRepository(_db);
            repo.WriteServerVersions([new(id, Local(id).Revision, _server.Order(order)!.Version)]).Should().Be(1);
            repo.Requeue(id, [SalesPushUnits.Backup], _clock.Now).Should().Be(BackfillRequeueOutcome.Requeued);
        }
        else Sql("UPDATE Label SET IsTentativeBackup=0 WHERE Id=@id", new { id });

        Local(id).StockSyncedAt.Should().BeNull();
        files.GetUnsynced().Should().BeEmpty();
        (await _svc.SyncOnceAsync()).OrdersPushed.Should().Be(1);
        var sent = LastOrder();
        sent.ReplayUndo.Should().BeFalse();
        sent.UndoOperationId.Should().BeNull();
        sent.CancelledAt.Should().Be(cancelled);
        sent.IsTentativeBackup.Should().BeFalse();
        _server.Order(order)!.Row.CancelledAt.Should().Be(cancelled);
        files.GetUnsynced().Should().ContainSingle();
    }

    [Fact]
    public async Task DivergedCancellation_RequeuedByBackfill_WaitsForShipment()
    {
        var (files, file, id) = await IptalliHeldAsync(150);
        var order = Guid.Parse(id);
        files.Update(files.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        Scalar<long?>("SELECT ServerCancelledAt FROM Label WHERE Id=@id", new { id }).Should().Be(150);

        // Eski kuyrukta iptal sevkten sonra. Karşılaştırma sunucuda satışın etkin olduğunu gösterdi.
        _server.MutateOrder(order, o => o with { CancelledAt = null, CancelReason = null });
        var repo = new SalesBackfillRepository(_db);
        repo.WriteServerVersions([new(id, Local(id).Revision, _server.Order(order)!.Version)]).Should().Be(1);
        repo.Requeue(id, [SalesPushUnits.Cancel], _clock.Now).Should().Be(BackfillRequeueOutcome.Requeued);
        Scalar<long?>("SELECT ServerCancelledAt FROM Label WHERE Id=@id", new { id }).Should().BeNull();

        var start = _server.PushCalls.Count;
        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(files))(default);
        var calls = _server.PushCalls.Skip(start).ToArray();
        calls.Select(c => c.Endpoint).Should().Equal(
            FakeSalesServer.OrdersSync, FakeSalesServer.ShipmentsSync, FakeSalesServer.OrdersSync);
        var first = calls[0].Orders.Orders!.Single();
        first.ReplayUndo.Should().BeTrue();
        first.CancelledAt.Should().BeNull();
        var cancelled = DateTimeOffset.FromUnixTimeSeconds(150);
        LastOrder().CancelledAt.Should().Be(cancelled);
        _server.Order(order)!.Row.CancelledAt.Should().Be(cancelled);
        Local(id).SyncedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 9000000)]
    [InlineData(0, 9000000)]
    public async Task FeedReplacesCancellation_RepushUsesLatestFraction(int seconds, long ticks)
    {
        var (_, _, id) = await ActiveHeldAsync();
        var order = Guid.Parse(id);
        Duzelt(id);
        await OtherCancellationAsync(order, "cancel");
        _server.Mode = 0;
        var at = DateTimeOffset.FromUnixTimeSeconds(_clock.Now);
        _server.MutateOrder(order, o => o with { CancelledAt = at.AddTicks(4000000) });
        await _svc.SyncOnceAsync();
        Scalar<long>("SELECT CancelSubsecondTicks FROM Label WHERE Id=@id", new { id }).Should().Be(4000000);

        var next = at.AddSeconds(seconds).AddTicks(ticks);
        _server.MutateOrder(order, o => o with { CancelledAt = next });
        var wire = JsonSerializer.SerializeToElement(_server.Order(order)!.ToItem()).Deserialize<SalesOrderItem>()!;
        var feed = new SalesFeedRepository(_db);
        var item = new SalesFeedItem(SalesFeedItemKind.Order, wire.ChangeSeq, null, SalesFeedMapper.ToCore(wire), null);
        feed.ApplyItem(item, [], [], new(false, false), _clock.Now, _server.LicenseId)
            .Status.Should().Be(SalesFeedApplyStatus.Applied);

        _labels.MarkPrinted([id], _clock.Now + 10);
        (await _svc.SyncOnceAsync()).OrdersPushed.Should().Be(1);
        LastOrder().CancelledAt.Should().Be(next);
        _server.Order(order)!.Row.CancelledAt.Should().Be(next);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PurgeDuringLostResponse_ScrubsStoredAndRetriedTextWhenEnabled(bool scrub)
    {
        var id = AddLabel(1000m, printedAt: 100);
        await _svc.SyncOnceAsync();
        _labels.MarkCancelled([id], 120, "customer");
        _labels.Uncancel([id]);
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        var original = LastOrder();
        original.UndoOperationId.Should().NotBeNull();
        original.DisplayName.Should().NotBeNullOrEmpty();
        original.MessageText.Should().NotBeEmpty();
        Sql("UPDATE SalesSyncState SET ScrubOrderText=@scrub WHERE Id=1", new { scrub });
        var customers = new CustomerRepository(_db);
        customers.RecordPurge(original.Platform, original.Username, _clock.Now, out _, out var count);
        count.Should().Be(scrub ? 1 : 0);
        var expected = scrub ? original with { DisplayName = null, MessageText = "" } : original;
        var stored = Scalar<string>("SELECT Value FROM Settings WHERE Key='push-attempt:' || @id", new { id });
        var frozen = JsonSerializer.Deserialize<LabelPushRow>(stored)!;
        frozen.DisplayName.Should().Be(expected.DisplayName);
        frozen.MessageText.Should().Be(expected.MessageText);
        frozen.OperationId.Should().Be(original.UndoOperationId!.Value);
        _labels.UpdatePrice(id, 900m);
        await _svc.SyncOnceAsync();
        LastOrder().Should().Be(expected);
        await _svc.SyncOnceAsync();
        LastOrder().Price.Should().Be(900m);
        LastOrder().DisplayName.Should().Be(expected.DisplayName);
        LastOrder().MessageText.Should().Be(expected.MessageText);
    }

    [Fact]
    public async Task Shipped_OldOfflineFile_WarnsOnlyAfterContinuousBlocking()
    {
        var (files, file, id) = await ActiveHeldAsync();
        files.Update(files.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = _clock.Now - 3600 });
        Duzelt(id);
        var log = new CapturingLogger<ShipmentSyncService>();
        var sender = ShipmentSender(files, log);
        await sender.PushPendingAsync(default);
        _clock.Now += 299;
        await sender.PushPendingAsync(default);
        log.Warnings.Should().BeEmpty();
        _clock.Now += 1;
        await sender.PushPendingAsync(default);
        log.Warnings.Should().ContainSingle().Which.Message.Should().Contain(file);
        await _svc.SyncOnceAsync();
        (await sender.PushPendingAsync(default)).Should().Be(1);
        _clock.Now += 301;
        await sender.PushPendingAsync(default);
        log.Warnings.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Shipped_SkippedTour_DiscardsStaleWait(bool modeOn, bool timer)
    {
        var (files, file, id) = await ActiveHeldAsync();
        Duzelt(id);
        files.Update(files.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = _clock.Now });
        var log = new CapturingLogger<ShipmentSyncService>();
        var sender = ShipmentSender(files, log);
        await sender.PushPendingAsync(default);
        await _svc.SyncOnceAsync();
        files.GetUnsynced().Should().ContainSingle();

        if (modeOn) Sql("UPDATE SalesSyncState SET Mode=1 WHERE Id=1");
        else _license.CurrentLicenseKey = null;
        _clock.Now += 3600;
        if (timer) await sender.SyncOnceAsync();
        else await sender.PushPendingAsync(default);
        _license.CurrentLicenseKey = _server.Lisans;
        Sql("UPDATE SalesSyncState SET Mode=0 WHERE Id=1");

        _labels.MarkPrinted([id], _clock.Now);
        await sender.PushPendingAsync(default);
        _clock.Now += 299;
        await sender.PushPendingAsync(default);
        log.Warnings.Should().BeEmpty();
        _clock.Now += 1;
        await sender.PushPendingAsync(default);
        log.Warnings.Should().ContainSingle().Which.Message.Should().Contain(file);
    }

    [Fact]
    public async Task Shipped_BlockedForFiveMinutes_WarnsWithFileId()
    {
        var (files, file, id) = await ActiveHeldAsync();
        files.Update(files.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = _clock.Now });
        Duzelt(id);
        var log = new CapturingLogger<ShipmentSyncService>();
        var sender = ShipmentSender(files, log);
        await sender.PushPendingAsync(default);
        log.Warnings.Should().BeEmpty();
        _clock.Now += 301;
        await sender.PushPendingAsync(default);
        await sender.PushPendingAsync(default);
        log.Warnings.Should().ContainSingle().Which.Message.Should().Contain(file);
        _server.Calls(FakeSalesServer.ShipmentsSync).Should().BeEmpty();
    }

    [Fact]
    public async Task CancelAfterShipment_NoDeadlock()
    {
        var (files, file, id) = await ActiveHeldAsync();
        files.Update(files.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        _labels.MarkCancelled([id], 150, "customer");
        AcilistaHeld(file, 1000m);
        var start = _server.PushCalls.Count;
        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(files))(default);
        _server.PushCalls.Skip(start).Select(c => c.Endpoint).Should().Equal(
            FakeSalesServer.ShipmentsSync, FakeSalesServer.OrdersSync);
        AssertRecancelled(id, 150);
        _server.Shipment(Guid.Parse(file))!.Row.CumulativeAmount.Should().Be(1000m);
    }
}
