using Dapper;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.Tests.Sync;

public sealed partial class SessionOrderSyncV2Tests
{
    // Kehanet, üretimdeki birleştirme ve seçim sorgularını kullanmaz. Her sürümü
    // komut veya yazım anında ikizden alır, masaüstünün gördüğü sürümü ayrı tutar.
    private readonly record struct ModelPrice(decimal Amount, long? Corrected, decimal? Paid);
    private readonly record struct ModelCancel(long? At, string? Reason);
    private readonly record struct ModelUnits(ModelPrice Price, ModelCancel Cancel, Guid? File,
        bool Backup, long? Printed, string? Batch, int? Seq)
    {
        public static ModelUnits From(FakeSalesServer.OrderBody o) => new(
            new(o.Price, o.PriceCorrectedAt?.ToUnixTimeSeconds(), o.PaidPrice),
            new(o.CancelledAt?.ToUnixTimeSeconds(), o.CancelReason), o.ShipmentId,
            o.IsTentativeBackup, o.PrintedAt?.ToUnixTimeSeconds(), o.PrintBatchId, o.PrintSeq);

        public static ModelUnits From(SyncOrderItem o) => new(
            new(o.Price, o.PriceCorrectedAt?.ToUnixTimeSeconds(), o.PaidPrice),
            new(o.CancelledAt?.ToUnixTimeSeconds(), o.CancelReason), o.ShipmentId,
            o.IsTentativeBackup, o.PrintedAt?.ToUnixTimeSeconds(), o.PrintBatchId, o.PrintSeq);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RandomInterleavings_ModelCheck(bool xImage)
    {
        if (xImage) _server.OrdersResponse = FakeSalesServer.PushResponseKind.V2BeforeReturns;
        var sender = ShipmentSender(new ShipmentRepository(_db));
        var api = Api();
        // İki sunucu aynı sabit 200 tohumu koşar. Şema tohum başına yeniden kurulmaz.
        foreach (var seed in Enumerable.Range(42000, 200))
        {
            var random = new Random(seed);
            var step = 0;
            try
            {
                var (files, file, id) = await ActiveHeldAsync();
                AcilistaHeld(file, 1000m);
                var order = Guid.Parse(id);
                var shipment = Guid.Parse(file);
                var replica = ReplicaId;
                var apply = new SalesPushApply(_db);
                FakeSalesServer.ServerOrder Server() => _server.Order(order)!;
                var history = new Dictionary<int, ModelUnits>();
                int Record()
                {
                    var row = Server();
                    history[row.Version] = ModelUnits.From(row.Row);
                    return row.Version;
                }

                var observed = Record();
                var local = history[observed];
                var acceptedPrice = local.Price.Amount;
                var priceStamp = -1;
                var cancelStamp = -1;
                var fileStamp = -1;
                int? priceEditBase = null, cancelEditBase = null;
                var shipAt = random.Next(10, 26);
                bool shipped = false, delivered = false, cancelAfter = false;
                var conflicts = 0;
                LabelPushRow? unresolved = null;
                LabelPushVerdict? duplicate = null;
                var receipts = new HashSet<Guid>();

                void Edit(bool price)
                {
                    if (price && local.Cancel.At is null && !delivered)
                    {
                        var amount = 600m + step;
                        var at = 200L + step;
                        using var write = DbWrite.Begin(_db);
                        Assert.Equal(1, _labels.UpdatePriceForCorrection(id, local.Price.Amount, true, false,
                            false, amount, at, write));
                        write.Commit();
                        local = local with { Price = new(amount, at, local.Price.Paid ?? local.Price.Amount) };
                        priceEditBase = observed;
                    }
                    else
                    {
                        cancelAfter = shipped && local.Cancel.At is null;
                        if (local.Cancel.At is null)
                        {
                            _labels.MarkCancelled([id], 200L + step, "customer");
                            local = local with { Cancel = new(200L + step, "customer") };
                        }
                        else
                        {
                            _labels.Uncancel([id]);
                            local = local with { Cancel = default };
                        }
                        cancelEditBase = observed;
                    }
                }

                async Task Command(bool price)
                {
                    if (price && !delivered && Server().Row.CancelledAt is null)
                    {
                        acceptedPrice = 800m + step;
                        await RemotePriceAsync(order, acceptedPrice);
                        priceStamp = Record();
                        Assert.NotNull(Server().PriceSetAt);
                    }
                    else
                    {
                        await OtherCancellationAsync(order, Server().Row.CancelledAt is null ? "cancel" : "uncancel");
                        cancelStamp = Record();
                    }
                }

                void CheckLocal()
                {
                    using var db = _db.Open();
                    var row = db.QuerySingle<(decimal Price, long? PriceCorrectedAt, decimal? PaidPrice,
                        long? CancelledAt, string? CancelReason, string? ShipmentId, long? PrintedAt,
                        string? PrintBatchId, int? PrintSeq, bool IsTentativeBackup, int? ServerVersion, long? SyncedAt)>("""
                        SELECT Price, PriceCorrectedAt, PaidPrice, CancelledAt, CancelReason, ShipmentId,
                               PrintedAt, PrintBatchId, PrintSeq, IsTentativeBackup, ServerVersion, SyncedAt
                        FROM Label WHERE Id=@id
                        """, new { id });
                    ModelUnits actual = new(new(row.Price, row.PriceCorrectedAt, row.PaidPrice),
                        new(row.CancelledAt, row.CancelReason),
                        row.ShipmentId is string link ? Guid.Parse(link) : null, row.IsTentativeBackup,
                        row.PrintedAt, row.PrintBatchId, row.PrintSeq);
                    Assert.Equal(local, actual);
                    Assert.Equal(observed, row.ServerVersion);
                    Assert.Equal(unresolved is not null || local != history[observed], row.SyncedAt is null);
                }

                async Task Push(bool lose = false, bool editInFlight = false)
                {
                    var attempt = _labels.RememberAttempts(1).SingleOrDefault();
                    if (attempt is null) return;
                    var item = SessionOrderSyncService.ToSyncOrderItem(attempt);
                    var sent = ModelUnits.From(item);
                    if (unresolved is not null)
                        Assert.Equal(unresolved, attempt);
                    else
                    {
                        // Her farklı birim bu taban üzerinde düzenlendi veya aynı değeri
                        // onaylayan yanıttan taşındı. Diğer üç birim yerelde düzenlenmedi.
                        Assert.Equal(observed, item.BaseVersion);
                        var basis = history[observed];
                        if (sent.Price != basis.Price) Assert.Equal(observed, priceEditBase);
                        if (sent.Cancel != basis.Cancel) Assert.Equal(observed, cancelEditBase);
                        Assert.Equal(basis with { Price = sent.Price, Cancel = sent.Cancel }, sent);
                        Assert.Equal(local with { Cancel = item.ReplayUndo ? default : local.Cancel }, sent);
                        if (item.ReplayUndo) Assert.True(cancelAfter && !delivered);
                    }
                    unresolved = attempt;
                    if (editInFlight) Edit(random.Next(2) == 0);
                    if (lose) _server.LoseNextResponse(FakeSalesServer.OrdersSync);
                    SyncedOrderV2Dto? reply = null;
                    try
                    {
                        reply = (await api.SyncOrdersV2Async(_server.LicenseId,
                            new SyncOrdersRequest([item], true, replica, 2, 0, 2))).Single();
                    }
                    catch (LicenseApiException) when (lose) { }
                    var version = Record();
                    var receipt = !xImage && item.UndoOperationId is { } op && !receipts.Add(op);
                    if (!receipt && (priceStamp < 0 || item.BaseVersion == version - 1))
                        acceptedPrice = sent.Price.Amount;
                    Assert.Equal(acceptedPrice, Server().Row.Price);
                    if (lose)
                    {
                        Assert.Null(reply);
                        CheckLocal();
                        return;
                    }

                    Assert.NotNull(reply);
                    var result = SessionOrderSyncService.ToVerdict(attempt, reply);
                    Assert.Equal(LabelPushApplyStatus.Applied, apply.Apply(result, _clock.Now, _server.LicenseId).Status);
                    duplicate = result;
                    unresolved = null;
                    var next = reply.Status == "applied" ? reply.Version!.Value : reply.Current!.Version;
                    var truth = history[next];
                    if (reply.Status == "applied") Assert.Equal(sent, truth);
                    var lost = new List<string>();
                    // K2 damgayı birimde, sürümü satırda tutar. Örneğin başka bir
                    // iptal komutu, önceden damgalı fiyatın tabanını da geçersiz kılar.
                    var newestStamp = Math.Max(fileStamp, Math.Max(priceStamp, cancelStamp));
                    if (sent.Price != truth.Price)
                    {
                        Assert.True(priceStamp >= 0 && newestStamp > observed && newestStamp <= next,
                            $"Fiyat: taban {observed}, damgalar {priceStamp}/{cancelStamp}/{fileStamp}, sürüm {next}, {reply.Reason}");
                        lost.Add("price");
                        local = local with { Price = truth.Price };
                    }
                    if (sent.Cancel != truth.Cancel)
                    {
                        Assert.True(cancelStamp >= 0 && newestStamp > observed && newestStamp <= next,
                            $"İptal: taban {observed}, damgalar {priceStamp}/{cancelStamp}/{fileStamp}, sürüm {next}, {reply.Reason}");
                        lost.Add("cancel");
                        local = local with { Cancel = truth.Cancel };
                        cancelAfter = false;
                    }
                    if (sent.File != truth.File)
                    {
                        Assert.True(fileStamp > observed && fileStamp <= next);
                        lost.Add("shipment");
                        local = local with { File = truth.File };
                    }
                    if (lost.Count > 0)
                    {
                        using var db = _db.Open();
                        var reason = db.QuerySingle<string>("""
                            SELECT Reason FROM SalesConflictLog WHERE LabelId=@id ORDER BY Id DESC LIMIT 1
                            """, new { id });
                        foreach (var unit in lost) Assert.Contains(unit, reason.Split("units=")[1].Split(','));
                        conflicts++;
                    }
                    Assert.True(conflicts == ConflictCount(id),
                        $"Çakışma: beklenen {conflicts}, yanıt {reply.Status} {reply.Reason}, makbuz {receipt}, " +
                        $"taban {observed}, sürüm {next}, gönderilen {sent}, sunucu {truth}");
                    if (local.Price != truth.Price)
                    {
                        Assert.Equal(observed, priceEditBase);
                        Assert.Equal(sent.Price, truth.Price);
                    }
                    if (local.Cancel != truth.Cancel)
                    {
                        Assert.Equal(observed, cancelEditBase);
                        Assert.Equal(sent.Cancel, truth.Cancel);
                    }
                    observed = next;
                    priceEditBase = local.Price == truth.Price ? null : observed;
                    cancelEditBase = local.Cancel == truth.Cancel ? null : observed;
                    CheckLocal();
                }

                async Task Timer()
                {
                    var waiting = shipped && !delivered;
                    var basis = history[observed];
                    // Seçim SQL'inden bağımsız: sadece henüz gönderilmemiş son iptal
                    // sevki izleyebilir. Önceki girişim de sonuçlanmış olmalıdır.
                    var pending = Local(id).SyncedAt is null;
                    if (local != basis || unresolved is not null) Assert.True(pending);
                    var onlyCancel = cancelAfter && basis.Cancel.At is null
                        && local with { Cancel = default } == basis;
                    var blocked = unresolved is not null || (pending && !onlyCancel);
                    var pushed = await sender.PushPendingAsync(default);
                    if (pushed == 0) return;
                    Assert.True(waiting && !blocked);
                    Assert.Equal(1, pushed);
                    Assert.Equal("shipped", _server.Shipment(shipment)!.Row.Status);
                    delivered = true;
                    if (Server().Row.ShipmentId is null)
                    {
                        Assert.NotNull(Server().ShipmentSetAt);
                        fileStamp = Record();
                    }
                }

                for (; step < 30; step++)
                {
                    if (step == shipAt)
                    {
                        files.Update(files.GetById(file)! with
                            { Status = ShipmentStatus.Shipped, ShippedAt = 200L + step });
                        shipped = true;
                        continue;
                    }
                    switch (random.Next(10))
                    {
                        case 0: case 1: Edit(price: false); break;
                        case 2: Edit(price: true); break;
                        case 3: await Command(price: true); break;
                        case 4: await Command(price: false); break;
                        case 5: await Push(lose: true); break;
                        case 6: await Push(editInFlight: true); break;
                        case 7 when duplicate is not null:
                            var before = Local(id);
                            Assert.Equal(LabelPushApplyStatus.AlreadyAcknowledged,
                                apply.Apply(duplicate, _clock.Now, _server.LicenseId).Status);
                            Assert.Equal(before, Local(id));
                            Assert.Equal(conflicts, ConflictCount(id));
                            break;
                        case 8: await Timer(); break;
                        default: await Push(); break;
                    }
                }

                for (var round = 0; round < 5 && (!delivered || Local(id).SyncedAt is null); round++)
                {
                    await Push();
                    await Timer();
                }
                Assert.True(delivered);
                Assert.Null(unresolved);
                Assert.NotNull(Local(id).SyncedAt);
                Assert.Equal(local, history[observed]);
                var final = Server().Row;
                Assert.Equal(acceptedPrice, final.Price);
                Assert.Equal(final.CancelledAt is null ? acceptedPrice : 0m, Credit(final));
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Tohum {seed}, adım {step}, X={xImage}", ex);
            }
        }
    }
}
