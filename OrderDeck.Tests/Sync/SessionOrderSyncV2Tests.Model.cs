using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.Sync;

public sealed partial class SessionOrderSyncV2Tests
{
    private enum Regime { Opening, Off, On }
    private enum Fault { None, Undelivered, LostReply, Partial }
    private enum Cancellation { Active, BeforeShipment, AfterShipment }
    private enum Unit { Price, Cancel, Backup, Print, Shipment }

    private readonly record struct ModelPrice(decimal Amount, long? Corrected, decimal? Paid);
    private readonly record struct ModelCancel(long? At, string? Reason);
    private readonly record struct ModelPrint(long? At, string? Batch, int? Seq);
    private readonly record struct ModelUnits(ModelPrice Price, ModelCancel Cancel, Guid? File,
        bool Backup, ModelPrint Print)
    {
        public static ModelUnits From(FakeSalesServer.OrderBody o) => new(
            new(o.Price, o.PriceCorrectedAt?.ToUnixTimeSeconds(), o.PaidPrice),
            new(o.CancelledAt?.ToUnixTimeSeconds(), o.CancelReason), o.ShipmentId,
            o.IsTentativeBackup, new(o.PrintedAt?.ToUnixTimeSeconds(), o.PrintBatchId, o.PrintSeq));

        public IEnumerable<Unit> Differences(ModelUnits other)
        {
            if (Price != other.Price) yield return Unit.Price;
            if (Cancel != other.Cancel) yield return Unit.Cancel;
            if (Backup != other.Backup) yield return Unit.Backup;
            if (Print != other.Print) yield return Unit.Print;
            if (File != other.File) yield return Unit.Shipment;
        }

        public decimal Share => File.HasValue && !Backup && Cancel.At is null ? Price.Amount : 0m;
    }

    private sealed record Attempt(LabelPushRow Snapshot, string Json, ModelUnits Sent, int Step);
    private sealed record Adoption(Attempt Attempt, ModelUnits State);
    private sealed record Stamp(int Version, long Ticks);

    private sealed class ModelLine(string id, ModelUnits initial)
    {
        public readonly string Id = id;
        public readonly Guid Order = Guid.Parse(id);
        public ModelUnits Local = initial;
        public int Observed;
        public readonly Dictionary<int, ModelUnits> History = new() { [0] = initial };
        public readonly Dictionary<Unit, Stamp> Stamps = [];
        public readonly List<Adoption> Adoptions = [];
        public readonly Dictionary<Unit, (int Step, int Seen, int Base)> Edits = [];
        public ModelUnits Basis => History[Observed];
        public Attempt? Pending;
        public bool Dirty;
        public bool After;
        public bool ActivePending;
        public int Conflicts;

        // Mali modelin girdileri komut ve kabul edilen gönderimdir. Nihai sunucu
        // satırından fiyat, iptal veya dosya tutarı okunarak beklenti kurulmaz.
        public decimal AcceptedPrice = initial.Price.Amount;
        public Cancellation AcceptedCancel;
        public bool Tentative = initial.Backup;
        public bool Linked = true;
        public decimal Share => Linked && !Tentative && AcceptedCancel == Cancellation.Active ? AcceptedPrice : 0m;

        public void CheckNewBase(ModelUnits sent, int? version)
        {
            Assert.Equal(Observed, version);
            foreach (var unit in sent.Differences(Basis))
            {
                // İlk düzenlemenin adımı ve gördüğü durum değişmez. O günden beri
                // benimsenen HER sürümde bu birim denemeyle aynı kalmış olmalı (I2).
                Assert.True(Edits.TryGetValue(unit, out var edit),
                    $"Yerel düzenleme yok {unit}. Taban {Basis}, yerel {Local}, tel {sent}");
                foreach (var adoption in Adoptions.Skip(edit.Seen))
                {
                    var first = adoption.Attempt;
                    Assert.True(first.Step <= edit.Step || (unit == Unit.Cancel && first.Snapshot.ReplayUndo));
                    Assert.DoesNotContain(unit, first.Sent.Differences(adoption.State));
                }
            }
        }
    }

    // Gerçek servisin HTTP sınırı. Zaman aşımı ve yanıt kaybı yalnız gerçekten
    // çıkan isteğe kurulur. Kısmi yanıtta sunucu bütün partiyi işlemiştir.
    private sealed class ModelTransport(FakeSalesServer server) : DelegatingHandler(server)
    {
        public Fault FaultMode;
        public Action<string>? Sending;
        public List<SyncedOrderV2Dto> Replies = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith(FakeSalesServer.OrdersSync, StringComparison.Ordinal))
                return await base.SendAsync(request, ct);
            Sending!(await request.Content!.ReadAsStringAsync(ct));
            if (FaultMode == Fault.Undelivered) server.EnqueueTimeout(FakeSalesServer.OrdersSync);
            if (FaultMode == Fault.LostReply) server.LoseNextResponse(FakeSalesServer.OrdersSync);
            var response = await base.SendAsync(request, ct);
            var raw = await response.Content.ReadAsStringAsync(ct);
            Replies = JsonSerializer.Deserialize<List<SyncedOrderV2Dto>>(raw, JsonSerializerOptions.Web)!;
            if (FaultMode == Fault.Partial && Replies.Count > 1)
            {
                Replies.RemoveAt(0);
                response.Content.Dispose();
                response.Content = new StringContent(JsonSerializer.Serialize(Replies, JsonSerializerOptions.Web),
                    Encoding.UTF8, "application/json");
            }
            return response;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RandomInterleavings_ModelCheck(bool xImage)
    {
        // ORDERDECK_MODEL_SEED ile sıra bağımsız tek tohum. Yalnız boş şema
        // kopyalanır. Sunucu, oturum, kuyruk ve zamanlayıcı her defasında yenidir.
        using var clean = new InMemorySqlite();
        new MigrationRunner(clean).Run();
        using var schema = (SqliteConnection)clean.Open();
        var seeds = Environment.GetEnvironmentVariable("ORDERDECK_MODEL_SEED") is { Length: > 0 } one
            ? [int.Parse(one)] : Enumerable.Range(42000, 200);
        var failures = new List<Exception>();
        foreach (var seed in seeds)
        {
            var trace = new List<string>();
            var mode = (Regime)(seed % 3);
            try
            {
                using var run = new SessionOrderSyncV2Tests(schema);
                await run.RunModelAsync(seed, mode, xImage, trace);
            }
            catch (Exception ex)
            {
                failures.Add(new InvalidOperationException(
                    $"ORDERDECK_MODEL_SEED={seed}, X={xImage}, kip={mode}, adımlar {string.Join(" → ", trace)}", ex));
            }
        }
        if (failures.Count != 0) throw new AggregateException(failures);
    }

    private async Task RunModelAsync(int seed, Regime mode, bool xImage, List<string> trace)
    {
        if (xImage) _server.OrdersResponse = FakeSalesServer.PushResponseKind.V2BeforeReturns;
        var random = new Random(seed);
        var file = Guid.NewGuid();
        var fileId = file.ToString("N");
        var files = new ShipmentRepository(_db);
        var sender = ShipmentSender(files);
        var lines = new List<ModelLine>();
        var step = 0;
        var shipped = false;
        var delivered = false;
        decimal frozenAmount = 0;
        // 40, üç kip arasında döner. İlk üç birikme açılış, Off ve canlı On'dur.
        var hasBacklog = (seed - 42000) % 40 == 0;
        var priceAtShipment = seed is 42001 or 42002 or 42006;
        var count = hasBacklog ? 2 : random.Next(2, 4);
        var shipAt = priceAtShipment ? 1 : hasBacklog ? 2 : random.Next(10, 25);

        files.Insert(new Shipment(fileId, _customerId, ShipmentStatus.Held, 100, 110, null, 1100m, SyncedAt: 120));
        for (int i = 0; i < count; ++i)
        {
            var price = i == 0 ? 1000m : 100m;
            long? printed = i == 0 || hasBacklog ? 100 : null;
            var backup = i == 2;
            var id = AddLabel(price, printedAt: printed);
            Sql("UPDATE Label SET ShipmentId=@fileId, IsTentativeBackup=@backup WHERE Id=@id", new { id, fileId, backup });
            lines.Add(new ModelLine(id, new(new(price, null, null), default, file, backup, new(printed, null, null))));
        }
        Assert.Equal(count, (await _svc.SyncOnceAsync()).OrdersPushed);
        AcilistaHeld(fileId, 1100m);
        var ownedOn = mode == Regime.On && seed % 2 == 0;
        var sessionId = Guid.Parse(_sessionId);
        var locked = mode == Regime.On && !ownedOn;
        if (!ownedOn) _server.ReleaseSession(sessionId);
        trace.Add(ownedOn ? "canlı" : "devredilmiş");
        if (ownedOn)
        {
            Assert.Equal(ReplicaId, _server.Session(sessionId)!.OwnerReplicaId);
            Assert.Null(_server.Session(sessionId)!.ReleasedAt);
        }
        Sql("UPDATE SalesSyncState SET Mode=@seen, ShipmentsDerivedAt=1 WHERE Id=1", new { seen = mode == Regime.On ? 1 : 0 });
        void SetRegime()
        {
            _server.Mode = mode == Regime.Off ? 0 : 1;
            _server.ModeChangedAt = mode == Regime.Opening ? DateTimeOffset.MaxValue : DateTimeOffset.UnixEpoch;
        }
        SetRegime();

        using var transport = new ModelTransport(_server);
        var service = new SessionOrderSyncService(Api(transport), _sessions, _labels, _license, _envelope,
            new HandoverGate(), new SalesPushApply(_db), _clock, _log);
        var receipts = new HashSet<Guid>();
        LabelPushVerdict? duplicate = null;
        FakeSalesServer.ServerOrder Server(ModelLine line) => _server.Order(line.Order)!;

        // Sevk öncesi iptalde türetilen dosyadan bağ çözülür. Sevk sonrası
        // iptalde ürün kargoda kalır, tutar donmuştur ve iade alacağı sıfırdır.
        void CheckCredit(ModelLine line, FakeSalesServer.OrderBody row)
        {
            switch (line.AcceptedCancel)
            {
                case Cancellation.BeforeShipment:
                    if (mode != Regime.Off) Assert.Null(row.ShipmentId);
                    Assert.Equal(0m, Credit(row));
                    break;
                case Cancellation.AfterShipment:
                    Assert.Equal(file, row.ShipmentId);
                    Assert.Equal(frozenAmount, _server.Shipment(file)!.Row.CumulativeAmount);
                    Assert.Equal(0m, Credit(row));
                    break;
                default:
                    Assert.Equal(line.AcceptedPrice, Credit(row));
                    break;
            }
        }

        Cancellation CancelPhase(ModelLine line) => delivered && line.Linked
            ? Cancellation.AfterShipment : Cancellation.BeforeShipment;

        void Record(ModelLine line)
        {
            var actual = Server(line);
            var state = ModelUnits.From(actual.Row);
            Assert.Equal(line.AcceptedPrice, state.Price.Amount);
            Assert.Equal(line.AcceptedCancel != Cancellation.Active, state.Cancel.At.HasValue);
            Assert.Equal(line.Tentative, state.Backup);
            Assert.Equal(line.Linked ? file : (Guid?)null, state.File);
            if (delivered) CheckCredit(line, actual.Row);
            if (line.History.TryGetValue(actual.Version, out var old)) Assert.Equal(old, state);
            else line.History.Add(actual.Version, state);
        }
        foreach (var line in lines) Record(line);

        void Edit(ModelLine line, Unit action)
        {
            var local = line.Local;
            // LabelService.Classify iptalli ve kargoya verilmiş satırları atlar.
            if (action == Unit.Price && (local.Cancel.At.HasValue ||
                (local.File.HasValue && files.GetById(fileId)!.Status == ShipmentStatus.Shipped)))
            {
                trace.Add($"fiyat atlandı{lines.IndexOf(line)}");
                return;
            }
            var id = line.Id;
            var at = 200L + step;
            using var write = DbWrite.Begin(_db);
            // Gerçek dosya farkı depodaki etiketlerden gelir. Beklenen tutarı
            // hesaplayan model, sınanan yerel dosyayı beslemez.
            decimal StoredShare()
            {
                var row = _labels.GetById(id, write)!;
                return row.CancelledAt is null
                    ? ShipmentAmountAdjuster.ShareDeltas([row], 1).GetValueOrDefault(fileId) : 0m;
            }
            var before = StoredShare();
            if (action == Unit.Price)
            {
                if (local.File is not null)
                    Assert.NotEqual(ShipmentStatus.Shipped, files.GetById(fileId, write)!.Status);
                var amount = 600m + step;
                Assert.Equal(1, _labels.UpdatePriceForCorrection(id, local.Price.Amount, local.Print.At.HasValue,
                    local.Backup, false, amount, at, write));
                line.Local = local with { Price = new(amount, local.Print.At is null ? local.Price.Corrected : at,
                    local.Price.Paid ?? (local.File.HasValue ? local.Price.Amount : null)) };
            }
            else if (action == Unit.Backup && local.Backup)
            {
                _labels.ConfirmTentativeBackups([id], write);
                line.Local = local with { Backup = false };
            }
            else if (action == Unit.Print && local.Print.At is null && local.Cancel.At is null)
            {
                var batch = $"local-{step}";
                _labels.MarkPrintedBatch([(id, 1)], at, batch, write);
                line.Local = local with { Print = new(at, batch, 1) };
            }
            else
            {
                action = Unit.Cancel;
                line.After = shipped && local.Cancel.At is null;
                line.ActivePending = line.After && !delivered && line.Dirty;
                if (local.Cancel.At is null)
                {
                    _labels.MarkCancelled([id], at, "customer", write);
                    line.Local = local with { Cancel = new(at, "customer") };
                }
                else
                {
                    _labels.Uncancel([id], write);
                    line.Local = local with { Cancel = default };
                }
            }
            var delta = StoredShare() - before;
            if (delta != 0) ShipmentAmountAdjuster.Apply(new Dictionary<string, decimal> { [fileId] = delta }, write);
            write.Commit();
            line.Edits[action] = (step, line.Adoptions.Count, line.Observed);
            line.Dirty = true;
            trace.Add($"yerel{lines.IndexOf(line)}.{action}");
        }

        async Task Command(ModelLine line, Unit action)
        {
            var order = line.Order;
            if (ownedOn)
            {
                // Diğer kopya canlı yayının etiketini değiştiremez. Kargo
                // kararı ise yayının devrini gerektirmez.
                var before = Server(line);
                trace.Add($"panel{lines.IndexOf(line)}.canlı");
                await OtherCommandAsync(order, "cancel", JsonSerializer.SerializeToElement(
                    new { items = new[] { order }, reason = "customer" }), live: true);
                Assert.Equal(before, Server(line));
                SetRegime();
                return;
            }
            DateTimeOffset at;
            if (action == Unit.Price && !delivered && line.AcceptedCancel == Cancellation.Active)
            {
                var amount = 800m + step;
                await RemotePriceAsync(order, amount);
                line.AcceptedPrice = amount;
                at = Server(line).PriceSetAt!.Value;
            }
            else if (action == Unit.Backup && line.Tentative)
            {
                await OtherCommandAsync(order, "confirm-backup", JsonSerializer.SerializeToElement(
                    new { backupOrderId = order }));
                line.Tentative = false;
                at = Server(line).BackupSetAt!.Value;
            }
            else if (action == Unit.Print && line.AcceptedCancel == Cancellation.Active && Server(line).Row.PrintedAt is null)
            {
                await OtherCommandAsync(order, "mark-printed", JsonSerializer.SerializeToElement(
                    new { batchId = $"panel-{step}", items = new[] { new { orderId = order, seq = 1 } } }));
                at = Server(line).Row.PrintedAt!.Value;
            }
            else
            {
                action = Unit.Cancel;
                var cancel = line.AcceptedCancel == Cancellation.Active;
                await OtherCancellationAsync(order, cancel ? "cancel" : "uncancel");
                line.AcceptedCancel = cancel ? CancelPhase(line) : Cancellation.Active;
                at = Server(line).CancelSetAt!.Value;
            }
            line.Stamps[action] = new(Server(line).Version, at.UtcTicks);
            Record(line);
            // Komut başka kopyada On'da verilir. Off tohumunda sıradaki yerel
            // gönderim yine Off kurallarıyla, damgalı birime karşı yapılır.
            SetRegime();
            trace.Add($"panel{lines.IndexOf(line)}.{action}");
        }

        void CheckLocal(ModelLine line)
        {
            using var db = _db.Open();
            var row = db.QuerySingle<(decimal Price, long? PriceCorrectedAt, decimal? PaidPrice,
                long? CancelledAt, string? CancelReason, string? ShipmentId, long? PrintedAt,
                string? PrintBatchId, int? PrintSeq, bool Backup, int? Version, long? SyncedAt, int Count)>("""
                SELECT Price, PriceCorrectedAt, PaidPrice, CancelledAt, CancelReason, ShipmentId,
                       PrintedAt, PrintBatchId, PrintSeq, IsTentativeBackup, ServerVersion, SyncedAt,
                       (SELECT COUNT(*) FROM SalesConflictLog WHERE LabelId=@id)
                FROM Label WHERE Id=@id
                """, new { id = line.Id });
            ModelUnits actual = new(new(row.Price, row.PriceCorrectedAt, row.PaidPrice),
                new(row.CancelledAt, row.CancelReason), row.ShipmentId is string link ? Guid.Parse(link) : null,
                row.Backup, new(row.PrintedAt, row.PrintBatchId, row.PrintSeq));
            Assert.Equal(line.Local, actual);
            Assert.Equal(line.Observed, row.Version);
            Assert.Equal(line.Dirty, row.SyncedAt is null);
            Assert.Equal(line.Conflicts, row.Count);
        }

        void CheckConflict(ModelLine line, Unit[] lost, int next, string? reason)
        {
            var log = Scalar<string>("SELECT Reason FROM SalesConflictLog WHERE LabelId=@id ORDER BY Id DESC LIMIT 1",
                new { id = line.Id });
            Assert.StartsWith(reason + ";", log);
            var units = log.Split("units=")[1].Split(',');
            Assert.Equal(lost.Length, units.Length);
            // K2'nin yazma izni birimdeki damgaya ve SATIR sürümüne bağlı.
            // Önce kaybedilen birimin kendi damgasını doğrula. O damga zaten
            // görülmüşse tabanı eskiten diğer komut da kayıtta bulunmalı.
            foreach (var unit in lost)
            {
                Assert.Contains(unit.ToString().ToLowerInvariant(), units);
                // K5 ve K6 tek başına da yazımı kilitler. K5 yüzünden iptal
                // kaldıysa ona bağlı kâğıdın reddi de aynı devirden kaynaklanır.
                var released = reason == "session-released" && locked;
                if (released)
                {
                    Assert.Contains($"session@{Server(line).SessionReleasedAt!.Value.UtcTicks}", log);
                    Assert.Contains($"base={line.Observed}; current={next};", log);
                    if (unit is Unit.Price or Unit.Cancel or Unit.Backup) continue;
                }
                if (unit == Unit.Price && reason == "shipment-shipped")
                {
                    Assert.True(delivered && line.Linked && mode != Regime.Off && !locked);
                    continue;
                }
                // K3'te üst neden K5/K6 da olabilir. Baskıyı engelleyen
                // komutun türünü güncel baskı alanı ayırt eder.
                var source = unit == Unit.Print && line.History[next].Print.At is null ? Unit.Cancel : unit;
                Assert.True(line.Stamps.TryGetValue(source, out var stamp),
                    $"Damga bulunamadı {source}, karar {unit}, kayıt {log}");
                Assert.Contains($"{source.ToString().ToLowerInvariant()}@{stamp.Ticks}", log);
                Assert.Contains($"base={line.Observed}; current={next};", log);
                // Baskı, iptalin yanıtından önce yapılmış ve başka birimin
                // onayıyla sonraki tura taşınmış olabilir (K3).
                var seen = line.Edits.TryGetValue(unit, out var edit) ? edit.Base : line.Observed;
                if (released && unit == Unit.Print && source == Unit.Cancel && lost.Contains(Unit.Cancel))
                {
                    Assert.NotNull(line.History[next].Cancel.At);
                    continue;
                }
                if (stamp.Version > seen)
                    Assert.True(stamp.Version <= next);
                else
                    Assert.True(line.Stamps.Any(pair => pair.Value.Version > seen && pair.Value.Version <= next
                        && log.Contains($"{pair.Key.ToString().ToLowerInvariant()}@{pair.Value.Ticks}")),
                        $"Görülmemiş damga bulunamadı. Karar {unit}, düzenleme tabanı {seen}, kayıt {log}");
            }
            line.Conflicts++;
        }

        void Resolve(ModelLine line, SyncedOrderV2Dto reply)
        {
            var first = line.Pending!;
            var sent = first.Sent;
            var next = reply.Status == "applied" ? reply.Version!.Value : reply.Current!.Version;
            var truth = line.History[next];
            var lost = sent.Differences(truth).ToArray();
            if (reply.Status == "applied") Assert.Empty(lost);
            if (lost.Length > 0) CheckConflict(line, lost, next, reply.Reason);
            foreach (var unit in lost) line.Edits.Remove(unit);
            line.Local = new(sent.Price == truth.Price ? line.Local.Price : truth.Price,
                sent.Cancel == truth.Cancel ? line.Local.Cancel : truth.Cancel,
                sent.File == truth.File ? line.Local.File : truth.File,
                sent.Backup == truth.Backup ? line.Local.Backup : truth.Backup,
                sent.Print == truth.Print ? line.Local.Print : truth.Print);
            if (sent.Cancel != truth.Cancel) line.After = false;
            line.Adoptions.Add(new(first, truth));
            line.Observed = next;
            line.Dirty = line.Local != truth;
            line.ActivePending = line.After && line.Local with { Cancel = default } != truth;
            line.Pending = null;
            duplicate = SessionOrderSyncService.ToVerdict(first.Snapshot, reply);
        }

        bool Eligible(ModelLine line) => line.Dirty &&
            (line.Pending is not null || !line.After || delivered || line.ActivePending);

        async Task Push(Fault fault = Fault.None, ModelLine? editInFlight = null)
        {
            trace.Add($"gönder({fault})");
            var expected = lines.Where(Eligible).ToArray();
            var batch = new List<(ModelLine Line, FakeSalesServer.ServerOrder Before)>();
            transport.FaultMode = fault;
            transport.Replies.Clear();
            transport.Sending = raw =>
            {
                var body = JsonSerializer.Deserialize<FakeSalesServer.OrdersBody>(raw, JsonSerializerOptions.Web)!;
                Assert.Equal(mode == Regime.On ? 1 : 0, body.SeenMode);
                if (ownedOn) Assert.Null(_server.Session(sessionId)!.ReleasedAt);
                using var json = JsonDocument.Parse(raw);
                using var db = _db.Open();
                var items = body.Orders!;
                Assert.InRange(items.Count, 1, SessionOrderSyncService.OrderBatchSize);
                trace.Add($"parti({items.Count})");
                foreach (var line in lines)
                {
                    var index = items.FindIndex(o => o.Id == line.Order);
                    if (index < 0) continue;
                    var item = items[index];
                    var wire = json.RootElement.GetProperty("orders")[index];
                    if (!delivered)
                    {
                        Assert.False(wire.TryGetProperty("cancelledAfterShipment", out var after) && after.GetBoolean(),
                            "Sevk sonrası iptal dosyadan önce gönderildi.");
                        Assert.False(line.After && item.CancelledAt.HasValue &&
                            item.CancelledAt.Value.ToUnixTimeSeconds() == line.Local.Cancel.At);
                    }
                    Assert.Contains(line, expected);
                    var stored = db.ExecuteScalar<string>("SELECT Value FROM Settings WHERE Key='push-attempt:' || @Id",
                        new { line.Id });
                    var frozen = JsonSerializer.Deserialize<LabelPushRow>(stored!)!;
                    Assert.NotEqual(Guid.Empty, frozen.OperationId);
                    var sent = ModelUnits.From(item);
                    if (line.Pending is { } previous)
                    {
                        Assert.Equal(previous.Snapshot, frozen);
                        Assert.Equal(previous.Json, wire.GetRawText());
                    }
                    else
                    {
                        line.CheckNewBase(sent, item.BaseVersion);
                        Assert.Equal(line.Local with { Cancel = item.ReplayUndo ? default : line.Local.Cancel }, sent);
                        if (item.ReplayUndo) Assert.True(line.After && !delivered);
                        line.Pending = new(frozen, wire.GetRawText(), sent, step);
                    }
                    batch.Add((line, Server(line)));
                }
                if (items.Count < SessionOrderSyncService.OrderBatchSize) Assert.Equal(expected.Length, batch.Count);
                if (editInFlight is not null) Edit(editInFlight, (Unit)random.Next(4));
            };

            var result = await service.SyncOnceAsync();
            Assert.Equal(transport.Replies.Count, result.OrdersPushed);
            if (hasBacklog && step == 4)
            {
                Assert.Equal(SessionOrderSyncService.OrderBatchSize, result.OrdersPushed);
                Assert.Empty(batch);
            }
            else Assert.Equal(expected.Length, batch.Count);
            foreach (var (line, before) in batch)
            {
                var attempt = line.Pending!;
                var item = attempt.Snapshot;
                if (fault == Fault.Undelivered)
                {
                    Assert.Equal(before, Server(line));
                }
                else
                {
                    var receipt = !xImage && item.UndoOperationId is { } op && !receipts.Add(op);
                    Assert.Equal(before.Version + (receipt ? 0 : 1), Server(line).Version);
                    if (!receipt && !locked)
                    {
                        bool Accept(Unit unit) => !line.Stamps.ContainsKey(unit) || item.ServerVersion == before.Version;
                        if (Accept(Unit.Price) && !(mode != Regime.Off && delivered && line.Linked))
                            line.AcceptedPrice = attempt.Sent.Price.Amount;
                        if (Accept(Unit.Cancel))
                        {
                            if (attempt.Sent.Cancel.At is null) line.AcceptedCancel = Cancellation.Active;
                            else if (line.AcceptedCancel == Cancellation.Active)
                                line.AcceptedCancel = CancelPhase(line);
                        }
                        if (Accept(Unit.Backup) && !attempt.Sent.Backup) line.Tentative = false;
                    }
                    Record(line);
                }
                if (transport.Replies.SingleOrDefault(r => r.Id == line.Order) is { } reply)
                    Resolve(line, reply);
                CheckLocal(line);
            }
        }

        void CheckDelivery()
        {
            var actual = _server.Shipment(file)!.Row;
            Assert.Equal("shipped", actual.Status);
            Assert.Equal(frozenAmount, actual.CumulativeAmount);
            delivered = true;
            foreach (var line in lines)
            {
                if (mode != Regime.Off && line.AcceptedCancel == Cancellation.BeforeShipment)
                {
                    line.Linked = false;
                    line.Stamps[Unit.Shipment] = new(Server(line).Version, Server(line).ShipmentSetAt!.Value.UtcTicks);
                }
                Record(line);
            }
        }

        async Task Ship()
        {
            shipped = true;
            if (mode == Regime.On)
            {
                // Kararlı On'da dosya kararı panelindir. Masaüstü zamanlayıcısı yazamaz.
                frozenAmount = lines.Sum(l => l.Share);
                var version = _server.Shipment(file)!.Version;
                var payload = JsonSerializer.SerializeToElement(
                    new { shipmentId = file, decision = "ship-now", expectedVersion = version });
                await OtherCommandAsync(null, "shipment-decision", payload, live: ownedOn);
                SetRegime();
                CheckDelivery();
                return;
            }
            // Off'ta yerel dosya tutarını, açılışta ise sevk anındaki sunucu
            // paylarını denetle. Beklentiyi gönderilen dosyadan alma.
            frozenAmount = lines.Sum(l => l.Local.Share);
            files.Update(files.GetById(fileId)! with { Status = ShipmentStatus.Shipped, ShippedAt = 200L + step });
        }

        async Task Timer()
        {
            trace.Add("zamanlayıcı");
            var ready = shipped && !delivered && !lines.Any(Eligible);
            var before = _server.Calls(FakeSalesServer.ShipmentsSync).Count;
            if (ready && mode == Regime.Opening) frozenAmount = lines.Sum(l => l.Share);
            var pushed = await sender.PushPendingAsync(default);
            var calls = _server.Calls(FakeSalesServer.ShipmentsSync).Skip(before).ToArray();
            if (mode == Regime.On) Assert.Empty(calls);
            var sent = calls.SelectMany(c => c.Shipments.Shipments!).Where(s => s.Status == "shipped").ToList();
            Assert.Equal(ready ? 1 : 0, sent.Count);
            if (ready)
            {
                Assert.Equal(1, pushed);
                Assert.Equal(file, sent.Single().Id);
                CheckDelivery();
            }
        }

        for (; step < 30; step++)
        {
            var index = random.Next(lines.Count);
            var line = lines[index];
            var action = random.Next(16);
            trace.Add($"[{step}]");
            if (step == shipAt)
            {
                trace.Add("sevk");
                await Ship();
                continue;
            }
            if (priceAtShipment && step <= 5)
            {
                // Panelden sevkte yerel dosya hâlâ Held. İkinci düzeltmeyi sunucu K6 ile reddeder.
                if (step is 0 or 2)
                {
                    Edit(lines[0], Unit.Price);
                    if (step == 2) Assert.Equal(ownedOn ? 602m : 600m, lines[0].Local.Price.Amount);
                }
                else if (step == 4)
                {
                    await Push();
                    if (ownedOn)
                    {
                        var reply = Assert.Single(transport.Replies);
                        Assert.Equal("rejected", reply.Status);
                        Assert.Equal("shipment-shipped", reply.Reason);
                    }
                }
                else await Timer();
                if (step == 5)
                {
                    Assert.True(delivered);
                    Assert.Equal(ownedOn ? 1000m : 600m, lines[0].AcceptedPrice);
                }
                continue;
            }
            if (hasBacklog && step < 8)
            {
                switch (step)
                {
                    case 0: Edit(lines[0], Unit.Price); break;
                    case 1:
                        _addedAt -= 1000;
                        for (int i = 0; i <= SessionOrderSyncService.OrderBatchSize; i++) AddLabel();
                        trace.Add("birikme");
                        break;
                    case 3: Edit(lines[1], Unit.Cancel); break;
                    case 4: case 6: await Push(); break;
                    default: await Timer(); break;
                }
                continue;
            }
            if (seed % 10 == 3 && step < 7)
            {
                switch (step)
                {
                    case 0: Edit(lines[0], Unit.Cancel); Edit(lines[0], Unit.Cancel); break;
                    case 1: Edit(lines[1], Unit.Price); break;
                    case 2: await Push(Fault.Undelivered); break;
                    case 3: Edit(lines[0], Unit.Price); break;
                    case 4: await Command(lines[0], Unit.Price); break;
                    case 5: await Push(Fault.Partial); break;
                    case 6: await Push(); break;
                }
                continue;
            }
            switch (action)
            {
                case 0: case 1: Edit(line, Unit.Cancel); break;
                case 2: Edit(line, Unit.Price); break;
                case 3: Edit(line, Unit.Print); break;
                case 4: Edit(line, Unit.Backup); break;
                case 5: await Command(line, Unit.Price); break;
                case 6: await Command(line, Unit.Cancel); break;
                case 7: await Command(line, random.Next(2) == 0 ? Unit.Print : Unit.Backup); break;
                case 8: await Push(Fault.LostReply); break;
                case 9: await Push(Fault.Undelivered); break;
                case 10: await Push(Fault.Partial); break;
                case 11: await Push(editInFlight: line); break;
                case 12 when duplicate is not null:
                    trace.Add("çift yanıt");
                    var before = Local(duplicate.LabelId);
                    Assert.Equal(LabelPushApplyStatus.AlreadyAcknowledged,
                        new SalesPushApply(_db).Apply(duplicate, _clock.Now, _server.LicenseId).Status);
                    Assert.Equal(before, Local(duplicate.LabelId));
                    CheckLocal(lines.Single(l => l.Id == duplicate.LabelId));
                    break;
                case 13: case 14: await Timer(); break;
                default: await Push(); break;
            }
        }

        for (var round = 0; round < 6 && (!delivered || lines.Any(l => l.Dirty)); round++)
        {
            trace.Add($"boşalt{round}");
            await Push();
            await Timer();
        }
        Assert.True(delivered);
        Assert.Equal(frozenAmount, _server.Shipment(file)!.Row.CumulativeAmount);
        Assert.False(_labels.HasUnsynced());
        foreach (var line in lines)
        {
            CheckLocal(line);
            Assert.Null(line.Pending);
            Assert.Equal(line.Local, line.Basis);
            var final = Server(line).Row;
            var end = ModelUnits.From(final);
            foreach (var unit in line.Local.Differences(end))
                Assert.True(line.Stamps[unit].Version > line.Observed);
            Assert.Equal(line.AcceptedPrice, final.Price);
            CheckCredit(line, final);
        }
    }
}
