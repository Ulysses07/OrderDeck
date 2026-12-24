using System.Diagnostics;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Chat;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Sync;

/// <summary>
/// v2 etiket gönderimi (spec 2026-10-13 §4.2, §5.2; W1-06): zarf ve her v2 alanı, <c>baseVersion = ServerVersion</c>,
/// <c>applied</c> onayının yazdıkları, uçuşta değişen satır (F05), onayın kuyruğa almaması (DM8), eski sunucunun
/// yanıtı, <c>ignored</c>/<c>rejected</c>'ın onayı (W1-08: sunucunun değeri uygulanır), tek gönderim kapısı, canlı
/// yolun ağı beklememesi ve
/// zarfın kimlik kuralları (bozuk kimlikte v1, geri yüklemeden sonra hello beklenir). Sunucu
/// <see cref="FakeSalesServer"/>.
/// </summary>
public sealed partial class SessionOrderSyncV2Tests : IDisposable
{
    private sealed class License(string key) : ICurrentLicenseProvider
    {
        public string? CurrentLicenseKey { get; set; } = key;
    }

    private sealed class Clock : IClock
    {
        public long Now = 1_760_000_000L;
        public long UnixNow() => Now;
    }

    private readonly FakeSalesServer _server = new();
    private readonly InMemorySqlite _db = new();
    private readonly License _license;
    private readonly Clock _clock = new();
    private readonly SessionRepository _sessions;
    private readonly LabelRepository _labels;
    private readonly CapturingLogger<SessionOrderSyncService> _log = new();
    private readonly CapturingLogger<SalesSyncEnvelope> _envelopeLog = new();
    private readonly SalesSyncEnvelope _envelope;
    private readonly SessionOrderSyncService _svc;
    private readonly string _customerId = Guid.NewGuid().ToString("N");
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private long _addedAt = 1_760_000_100L;

    public SessionOrderSyncV2Tests() : this(null) { }

    private SessionOrderSyncV2Tests(Microsoft.Data.Sqlite.SqliteConnection? schema)
    {
        if (schema is null) new MigrationRunner(_db).Run();
        else
        {
            using var target = (Microsoft.Data.Sqlite.SqliteConnection)_db.Open();
            schema.BackupDatabase(target);
        }
        _sessions = new SessionRepository(_db);
        _labels = new LabelRepository(_db);
        _license = new License(_server.Lisans);
        new CustomerRepository(_db).Insert(new Customer(_customerId, "tiktok", "ornek_alici", "Örnek Alıcı",
            null, 1, 1, false, null, null, 0, 0m, null, null, null));
        _sessions.Insert(new StreamSession(_sessionId, "Örnek yayın", 1_760_000_000L, null, new[] { "tiktok" }, null));
        _envelope = TestSalesEnvelope.For(_db, _license, _envelopeLog);
        _svc = new SessionOrderSyncService(Api(), _sessions, _labels, _license, _envelope, new HandoverGate(),
            new SalesPushApply(_db), _clock, _log);
    }

    public void Dispose()
    {
        _db.Dispose();
        _server.Dispose();
    }

    private LicenseApiClient Api(HttpMessageHandler? handler = null) => new(
        new HttpClient(handler ?? _server, disposeHandler: false) { BaseAddress = new Uri("https://test.local") },
        new LicenseTokenStore());

    private Guid ReplicaId => new ReplicaIdentityRepository(_db).GetReplicaId()!.Value;

    private string AddLabel(decimal price = 100m, string? code = "A1", long? printedAt = null)
    {
        var id = Guid.NewGuid().ToString("N");
        _labels.Insert(new Label(id, _sessionId, _customerId, "tiktok", "ornek_alici", "alıyorum", code, price,
            _addedAt++, printedAt, DisplayName: "Örnek Alıcı"));
        return id;
    }

    private sealed record LocalRow(long? SyncedAt, long? StockSyncedAt, long? ServerVersion, long Revision);

    private LocalRow Local(string id)
    {
        using var c = _db.Open();
        return c.QuerySingle<LocalRow>(
            "SELECT SyncedAt, StockSyncedAt, ServerVersion, Revision FROM Label WHERE Id = @id", new { id });
    }

    private void Sql(string sql, object? args = null)
    {
        using var c = _db.Open();
        c.Execute(sql, args);
    }

    /// <summary>Göç 049 şemasındaki veritabanına ana veritabanının müşterisi, doğrudan SQL ile, eski şemanın kolonlarıyla
    /// (öbür kolonlar varsayılan; bu müşteride hepsi boş ya da sıfır): bugünkü <see cref="CustomerRepository.Insert"/> eski
    /// şemada koşamaz, mezar taşı boşaltması göç 056'nın fatura kolonlarını da yazar.</summary>
    private void InsertCustomerOn049(InMemorySqlite db)
    {
        var c = new CustomerRepository(_db).GetById(_customerId)!;
        using var conn = db.Open();
        conn.Execute(@"INSERT INTO Customer (Id, Platform, Username, IdentityKey, DisplayName, FirstSeenAt, LastSeenAt)
                       VALUES (@Id, @Platform, @Username, @IdentityKey, @DisplayName, @FirstSeenAt, @LastSeenAt)",
            new
            {
                c.Id, c.Platform, c.Username, IdentityKey = CustomerIdentity.KeyOrNull(c.Username), c.DisplayName,
                c.FirstSeenAt, c.LastSeenAt,
            });
    }

    private static JsonElement OrderJson(FakeSalesServer.PushCall call, string id) =>
        call.Json.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("id").GetGuid() == Guid.Parse(id));

    // ── gövde ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(130, true)]
    [InlineData(140, false)]
    [InlineData(150, false)]
    public async Task EskiKuyruk_IsaretsizIptal_YalnizSevktenOnceyseKanitGonderir(long cancelledAt, bool before)
    {
        var shipment = Guid.NewGuid().ToString("N");
        var shipments = new ShipmentRepository(_db);
        shipments.Insert(new Shipment(shipment, _customerId, ShipmentStatus.Shipped, 100, 110, 140, 100m));
        var id = AddLabel();
        // 0.9.15 iptal saatini yazdı, Settings içinde iptal sırası yok.
        Sql("""
            UPDATE Label SET ShipmentId=@shipment, CancelledAt=@cancelledAt, CancelReason='customer',
                SyncedAt=NULL, StockSyncedAt=NULL, Revision=Revision+1 WHERE Id=@id
            """, new { shipment, cancelledAt, id });

        if (cancelledAt > 140)
        {
            // Kesin sonraki iptalde önce sevk anındaki etkin hâl gider.
            var undo = _labels.GetUnsyncedForPush(10).Should().ContainSingle().Which;
            undo.ReplayUndo.Should().BeTrue();
            undo.CancelledAt.Should().BeNull();
            shipments.GetUnsynced().Should().BeEmpty();
            await _svc.SyncOnceAsync();
            Local(id).SyncedAt.Should().BeNull();
        }
        _labels.GetUnsyncedForPush(10).Any(l => l.Id == id).Should().Be(before);
        if (before)
            shipments.GetUnsynced().Should().BeEmpty();
        else
        {
            var file = shipments.GetUnsynced().Should().ContainSingle().Which;
            shipments.MarkSynced(shipment, 160, file.Revision);
        }

        await _svc.SyncOnceAsync();
        var row = OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), id);
        row.TryGetProperty("cancelledBeforeShipment", out var proof).Should().Be(before);
        if (before) proof.GetBoolean().Should().BeTrue();
        row.TryGetProperty("cancelledAfterShipment", out _).Should().BeFalse();
        Local(id).SyncedAt.Should().NotBeNull();
    }

    [Fact]
    public void EskiKuyruk_Goc049_AraOnayYenidenAcilistaTekrarlanmaz()
    {
        var path = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.db");
        var id = Guid.NewGuid().ToString("N");
        var file = Guid.NewGuid().ToString("N");
        try
        {
            using (var db = new InMemorySqlite(path))
            {
                new MigrationRunner(db, EmbeddedMigrationScripts.UpTo(49)).Run();
                new SessionRepository(db).Insert(_sessions.GetById(_sessionId)!);
                InsertCustomerOn049(db);
                new ShipmentRepository(db).Insert(new Shipment(file, _customerId, ShipmentStatus.Held,
                    100, 110, null, 0m, SyncedAt: 120));
                using var conn = db.Open();
                conn.Execute("""
                    INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, MessageText, Price, AddedAt,
                                       PrintedAt, ShipmentId, CancelledAt, CancelReason, SyncedAt, StockSyncedAt, ServerVersion)
                    SELECT @id, @session, Id, Platform, Username, '', 100, 100, 110, @file, 130, 'customer', 131, 131, 2
                    FROM Customer;
                    UPDATE Label SET CancelledAt=NULL, CancelReason=NULL, SyncedAt=NULL, StockSyncedAt=NULL,
                        Revision=Revision+1 WHERE Id=@id;
                    UPDATE Shipment SET Status='Shipped', ShippedAt=140, CumulativeAmount=100, SyncedAt=NULL,
                        Revision=Revision+1 WHERE Id=@file;
                    UPDATE Label SET CancelledAt=150, CancelReason='customer', SyncedAt=NULL, StockSyncedAt=NULL,
                        Revision=Revision+1 WHERE Id=@id;
                    """, new { id, file, session = _sessionId });
            }

            using (var db = new InMemorySqlite(path))
            {
                new MigrationRunner(db).Run();
                var labels = new LabelRepository(db);
                var undo = labels.RememberAttempts(10).Should().ContainSingle().Which;
                undo.ReplayUndo.Should().BeTrue();
                undo.CancelledAt.Should().BeNull();
                new ShipmentRepository(db).GetUnsynced().Should().BeEmpty();
                var verdict = new LabelPushVerdict(id, undo.Revision, LabelPushVerdictKind.Applied, [],
                    null, null, undo, AppliedVersion: 3);
                new SalesPushApply(db).Apply(verdict, 160, _server.LicenseId).Status.Should().Be(LabelPushApplyStatus.Applied);
            }

            using (var db = new InMemorySqlite(path))
            {
                var labels = new LabelRepository(db);
                var shipments = new ShipmentRepository(db);
                labels.GetUnsyncedForPush(10).Should().BeEmpty();
                var pending = shipments.GetUnsynced().Should().ContainSingle().Which;
                shipments.MarkSynced(file, 170, pending.Revision);
                var last = labels.GetUnsyncedForPush(10).Should().ContainSingle().Which;
                last.CancelledAt.Should().Be(150);
                last.ServerVersion.Should().Be(3);
                last.ReplayUndo.Should().BeFalse();
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(130, 150, 120L)]
    [InlineData(140, 140, 120L)]
    [InlineData(140, 140, null)]
    public async Task AyniDosya_OnceIptalSonraSevkSonraIptal(long firstAt, long lastAt, long? syncedAt)
    {
        var shipment = Guid.NewGuid().ToString("N");
        var shipments = new ShipmentRepository(_db);
        shipments.Insert(new Shipment(shipment, _customerId, ShipmentStatus.Held, 100, 110, null, 200m, SyncedAt: syncedAt));
        var first = AddLabel();
        var last = AddLabel();
        Sql("UPDATE Label SET ShipmentId = @shipment WHERE Id IN (@first, @last)", new { shipment, first, last });
        await _svc.SyncOnceAsync();

        _labels.MarkCancelled([first], firstAt, "customer");
        shipments.Update(shipments.GetById(shipment)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        _labels.MarkCancelled([last], lastAt, "customer");

        // Önceki satışın geç gelen yanıtı yeni iptalin sırasını silemez.
        _labels.MarkSynced(first, 145, Local(first).Revision - 1, Guid.NewGuid());
        new LabelRepository(_db).GetUnsyncedForPush(10).Select(l => l.Id).Should().Equal(first);
        new ShipmentRepository(_db).GetUnsynced().Should().BeEmpty("ilk iptal onaylanmadan kargo gitmez");
        shipments.GetUnsynced(1).Should().BeEmpty();
        await _svc.SyncOnceAsync();
        OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), first)
            .GetProperty("cancelledBeforeShipment").GetBoolean().Should().BeTrue();
        Local(first).SyncedAt.Should().NotBeNull();
        Local(last).SyncedAt.Should().BeNull();
        var file = shipments.GetUnsynced().Should().ContainSingle().Which;
        shipments.MarkSynced(shipment, 160, file.Revision);
        await _svc.SyncOnceAsync();
        OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), last)
            .TryGetProperty("cancelledBeforeShipment", out _).Should().BeFalse();
        Local(last).SyncedAt.Should().NotBeNull();
        using var db = _db.Open();
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM Settings WHERE Key LIKE 'push-attempt:%'")
            .Should().Be(0, "onaylanan denemeler silinir");
    }

    [Theory]
    [InlineData(130, 150, false)]
    [InlineData(140, 140, false)]
    [InlineData(130, 150, true)]
    public async Task ModOnAcilisi_MevcutHeld_GeriAlSevkEtYenidenIptal(long firstAt, long lastAt, bool legacy)
    {
        var shipment = Guid.NewGuid();
        var file = shipment.ToString("N");
        var shipments = new ShipmentRepository(_db);
        shipments.Insert(new Shipment(file, _customerId, ShipmentStatus.Held, 100, 110, null, 100m, SyncedAt: 120));
        var id = AddLabel();
        var cancelled = AddLabel();
        Sql("UPDATE Label SET ShipmentId = @file WHERE Id IN (@id, @cancelled)", new { file, id, cancelled });
        await _svc.SyncOnceAsync();
        _labels.MarkCancelled([id, cancelled], firstAt, "customer");
        await _svc.SyncOnceAsync();
        _server.Order(Guid.Parse(id))!.Row.CancelledAt.Should().NotBeNull();

        if (legacy)
        {
            // 0.9.15 yalnız etiket satırını günceller. İki işlem için de Settings işareti yok.
            Sql("""
                UPDATE Label SET CancelledAt=NULL, CancelReason=NULL, SyncedAt=NULL, StockSyncedAt=NULL,
                    Revision=Revision+1 WHERE Id=@id
                """, new { id });
        }
        else _labels.Uncancel([id]);
        shipments.Update(shipments.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        if (legacy)
            Sql("""
                UPDATE Label SET CancelledAt=@lastAt, CancelReason='customer', SyncedAt=NULL, StockSyncedAt=NULL,
                    Revision=Revision+1 WHERE Id=@id
                """, new { lastAt, id });
        else _labels.MarkCancelled([id], lastAt, "customer");

        // Sunucu kipi açtı ve Held dosyasını türetti. Kopya henüz kipi görmedi.
        _server.Mode = 1;
        _server.ModeChangedAt = DateTimeOffset.UtcNow.AddSeconds(1);
        _server.SeedShipment(new FakeSalesServer.ShipmentBody(shipment, _customerId, "held", 0m,
            DateTimeOffset.FromUnixTimeSeconds(100), DateTimeOffset.FromUnixTimeSeconds(110), null),
            origin: ReplicaId, derived: true);
        var shipping = ShipmentSender(shipments);
        var start = _server.PushCalls.Count;
        await SyncFlushService.DrainSalesAsync(_svc, shipping)(default);

        var saved = _server.Order(Guid.Parse(id))!;
        saved.Row.ShipmentId.Should().Be(shipment, "sevk sırasında geri alınmış iptalin bağı çözülmez");
        saved.ShipmentSetAt.Should().BeNull();
        saved.Row.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(lastAt));
        _server.Order(Guid.Parse(cancelled))!.Row.ShipmentId.Should().BeNull("diğer iptal geri alınmadı");
        _server.Shipment(shipment)!.Row.CumulativeAmount.Should().Be(100m);
        _server.PushCalls.Skip(start).Select(c => c.Endpoint).Should().Equal(
            FakeSalesServer.OrdersSync, FakeSalesServer.ShipmentsSync, FakeSalesServer.OrdersSync);
        var orders = _server.Calls(FakeSalesServer.OrdersSync);
        orders[^2].Orders.Orders!.Single().CancelledAt.Should().BeNull();
        orders[^2].Orders.Orders!.Single().CancelReason.Should().BeNull();
        OrderJson(orders[^2], id).GetProperty("replayUndo").GetBoolean().Should().BeTrue();
        var explicitOrder = OrderJson(orders[^1], id).TryGetProperty("cancelledAfterShipment", out var after);
        explicitOrder.Should().Be(!legacy);
        if (explicitOrder) after.GetBoolean().Should().BeTrue();
        _labels.GetById(id)!.ShipmentId.Should().Be(file);
        Local(id).SyncedAt.Should().NotBeNull();
        shipments.GetUnsynced().Should().BeEmpty();
    }

    [Theory]
    [InlineData(140L)]
    [InlineData(null)]
    public async Task EskiKuyruk_SiraBelirsizse_GeriAlmaUretmedenBagiKorur(long? shippedAt)
    {
        var (shipments, file, id) = await IptalliHeldAsync(140);
        var shipment = Guid.Parse(file);
        shipments.Update(shipments.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = shippedAt });
        // 0.9.15 etiketi tekrar kuyruğa aldı. Aynı iptalin tekrarı da olabilir.
        Sql("UPDATE Label SET SyncedAt=NULL, StockSyncedAt=NULL, Revision=Revision+1 WHERE Id=@id", new { id });
        _server.Mode = 1;
        _server.ModeChangedAt = DateTimeOffset.UtcNow.AddSeconds(1);
        _server.SeedShipment(new FakeSalesServer.ShipmentBody(shipment, _customerId, "held", 0m,
            DateTimeOffset.FromUnixTimeSeconds(100), DateTimeOffset.FromUnixTimeSeconds(110), null),
            origin: ReplicaId, derived: true);

        var start = _server.PushCalls.Count;
        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(shipments))(default);
        var saved = _server.Order(Guid.Parse(id))!;
        saved.Row.ShipmentId.Should().Be(shipment);
        saved.ShipmentSetAt.Should().BeNull();
        saved.Row.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(140));
        _server.PushCalls.Skip(start).Select(c => c.Endpoint).Should().Equal(
            FakeSalesServer.ShipmentsSync, FakeSalesServer.OrdersSync);
        var row = OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), id);
        row.TryGetProperty("replayUndo", out _).Should().BeFalse();
        row.TryGetProperty("cancelledAfterShipment", out _).Should().BeFalse();
        Local(id).SyncedAt.Should().NotBeNull();
    }

    private ShipmentSyncService ShipmentSender(ShipmentRepository shipments, CapturingLogger<ShipmentSyncService>? log = null)
    {
        var store = new SettingsStore(Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.json"));
        return new ShipmentSyncService(Api(), shipments, store, new AppSettings(), _license, _envelope,
            _clock, log ?? new CapturingLogger<ShipmentSyncService>(), salesState: new SalesSyncStateRepository(_db));
    }

    private async Task OtherCancellationAsync(Guid order, string kind)
    {
        var items = new[] { order };
        var payload = kind == "cancel"
            ? JsonSerializer.SerializeToElement(new { items, reason = "customer" })
            : JsonSerializer.SerializeToElement(new { items });
        await OtherCommandAsync(order, kind, payload);
        _server.Order(order)!.CancelSetAt.Should().NotBeNull();
    }

    private async Task OtherCommandAsync(Guid? order, string kind, JsonElement payload, bool live = false)
    {
        if (!live) _server.ReleaseSession(Guid.Parse(_sessionId));
        _server.Mode = 1;
        _server.ModeChangedAt = DateTimeOffset.UtcNow.AddSeconds(1);
        _server.MinClientVersion = "0.9.16";
        using var http = new HttpClient(_server, disposeHandler: false) { BaseAddress = new Uri("https://test.local") };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("OrderDeck-WPF/0.9.16");
        var other = new LicenseApiClient(http, new LicenseTokenStore());
        var command = await other.PostSalesCommandAsync(_server.LicenseId, new SalesCommandRequest(
            Guid.NewGuid(), _server.OtherReplicaId, 2, 1, kind, payload,
            order is { } id ? [new(id, _server.Order(id)!.Version)] : []));
        if (live && order is not null)
        {
            command.StatusCode.Should().Be(409);
            (command.Problem?.Code).Should().Be("session-live");
        }
        else command.StatusCode.Should().Be(200);
    }

    private void Duzelt(string id)
    {
        using var write = DbWrite.Begin(_db);
        _labels.UpdatePriceForCorrection(id, 1000m, true, false, false, 800m, 125, write).Should().Be(1);
        write.Commit();
    }

    private void AcilistaHeld(string file, decimal amount)
    {
        _server.Mode = 1;
        _server.ModeChangedAt = DateTimeOffset.UtcNow.AddSeconds(1);
        _server.SeedShipment(new FakeSalesServer.ShipmentBody(Guid.Parse(file), _customerId, "held", amount,
            DateTimeOffset.FromUnixTimeSeconds(100), DateTimeOffset.FromUnixTimeSeconds(110), null),
            origin: ReplicaId, derived: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NormalGeriAlma_KayipYanittaYokSayilanFiyat_BaskaKopyaninDuzeltmesiniEzmez(bool laterPrint)
    {
        var file = Guid.NewGuid().ToString("N");
        var shipments = new ShipmentRepository(_db);
        shipments.Insert(new Shipment(file, _customerId, ShipmentStatus.Held, 100, 110, null, 1000m, SyncedAt: 120));
        var id = AddLabel(1000m, printedAt: laterPrint ? null : 100);
        var order = Guid.Parse(id);
        Sql("UPDATE Label SET ShipmentId = @file WHERE Id = @id", new { file, id });
        await _svc.SyncOnceAsync();
        _labels.MarkCancelled([id], 115, "customer");
        _labels.Uncancel([id]);
        AcilistaHeld(file, 1000m);
        await OtherCommandAsync(order, "set-code-price", JsonSerializer.SerializeToElement(new
        {
            sessionId = Guid.Parse(_sessionId), alsoSelectedIds = new[] { order }, newPrice = 800m,
        }));
        _server.Order(order)!.PriceSetAt.Should().NotBeNull();
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        _server.Order(order)!.Row.Price.Should().Be(800m);
        Local(id).SyncedAt.Should().BeNull();
        var batch = Guid.NewGuid().ToString("N");
        if (laterPrint) _labels.MarkPrintedBatch([(id, 1)], 125, batch);

        var sender = ShipmentSender(shipments);
        await SyncFlushService.DrainSalesAsync(_svc, sender)(default);
        shipments.Update(shipments.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        await sender.SyncOnceAsync();
        _server.Order(order)!.Row.Price.Should().Be(800m, "yok sayılan eski fiyat yeni sürümle yinelenemez");
        _labels.GetById(id)!.Price.Should().Be(800m);
        _labels.GetPaidPrices([id])[id].Should().Be(1000m);
        if (laterPrint)
        {
            _server.Order(order)!.Row.PrintBatchId.Should().Be(batch);
            _server.Order(order)!.Row.PrintedAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(125));
        }
        _server.Shipment(Guid.Parse(file))!.Row.CumulativeAmount.Should().Be(800m);
        Local(id).SyncedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NormalGeriAlma_UcustaFiyatVeYenidenIptal_FiyatSevktenOnceKendiOnayiniAlir(bool otherUndo)
    {
        var (shipments, file, id) = await IptalliHeldAsync(120, 1000m, printedAt: 100);
        var order = Guid.Parse(id);
        _labels.Uncancel([id]);
        var hold = _server.Hold(FakeSalesServer.OrdersSync);
        var flight = _svc.SyncOnceAsync();
        try
        {
            await hold.Arrived.WaitAsync(TestPatience.Upper);
            Duzelt(id);
            shipments.Update(shipments.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
            _labels.MarkCancelled([id], 150, "customer");
            AcilistaHeld(file, 0m);
            if (otherUndo) await OtherCancellationAsync(order, "uncancel");
        }
        finally { hold.Release(); }
        await flight;
        Local(id).SyncedAt.Should().BeNull();
        var sender = ShipmentSender(shipments);
        await SyncFlushService.DrainSalesAsync(_svc, sender)(default);
        await sender.SyncOnceAsync();

        var saved = _server.Order(order)!.Row;
        saved.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(150),
            "iki geri alma da etkin değeri verdi, sonraki iptal bağımsızdır");
        saved.Price.Should().Be(800m, "fiyat ayrı bir kabul veya ret almalı");
        saved.PaidPrice.Should().Be(1000m);
        _labels.GetById(id)!.CancelledAt.Should().Be(150L);
        _labels.GetById(id)!.Price.Should().Be(800m);
        Local(id).SyncedAt.Should().NotBeNull();
        _server.Shipment(Guid.Parse(file))!.Row.Status.Should().Be("shipped");
        _server.Shipment(Guid.Parse(file))!.Row.CumulativeAmount.Should().Be(800m);
        new CustomerRepository(_db).GetById(_customerId)!.TotalAmount.Should().Be(0m);
        ConflictCount(id).Should().Be(0);
    }

    [Fact]
    public async Task NormalGeriAlma_Reddedilince_BekleyenFiyatSunucudakiIptaliGeriAlmaz()
    {
        var (shipments, file, id) = await IptalliHeldAsync(120, 1000m, printedAt: 100);
        var order = Guid.Parse(id);
        _labels.Uncancel([id]);
        AcilistaHeld(file, 0m);
        await OtherCancellationAsync(order, "uncancel");
        await OtherCancellationAsync(order, "cancel");
        var cancelled = _server.Order(order)!.Row.CancelledAt!.Value;
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        Duzelt(id);
        shipments.Update(shipments.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        _labels.MarkCancelled([id], 150, "customer");
        await _svc.SyncOnceAsync();

        var edit = _labels.GetUnsyncedForPush(10).Should().ContainSingle().Which;
        edit.Price.Should().Be(800m);
        edit.CancelledAt.Should().Be(cancelled.ToUnixTimeSeconds());
        edit.ReplayUndo.Should().BeFalse();
        edit.CancelledAfterShipment.Should().BeFalse();
        shipments.GetUnsynced().Should().BeEmpty();
        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(shipments))(default);
        _server.Order(order)!.Row.CancelledAt.Should().Be(cancelled);
        _server.Order(order)!.Row.Price.Should().Be(800m);
        Local(id).SyncedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task NormalGeriAlma_KayipOnay_BaskaIptalAyniDosyayiFiyattanOnceSevkEdemez()
    {
        var (shipments, file, id) = await IptalliHeldAsync(120, 1000m, printedAt: 100);
        var other = AddLabel(100m, printedAt: 100);
        Sql("UPDATE Label SET ShipmentId = @file WHERE Id = @other", new { file, other });
        await _svc.SyncOnceAsync();
        _labels.Uncancel([id]);
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        _server.Order(Guid.Parse(id))!.Row.CancelledAt.Should().BeNull();
        Duzelt(id);
        shipments.Update(shipments.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140, CumulativeAmount = 900m });
        _labels.MarkCancelled([other], 150, "customer");
        AcilistaHeld(file, 1100m);
        var start = _server.PushCalls.Count;
        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(shipments))(default);

        _server.Order(Guid.Parse(id))!.Row.Price.Should().Be(800m);
        _labels.GetById(id)!.Price.Should().Be(800m);
        _server.Order(Guid.Parse(other))!.Row.CancelledAt.Should().NotBeNull();
        _server.Shipment(Guid.Parse(file))!.Row.CumulativeAmount.Should().Be(900m);
        _server.PushCalls.Skip(start).Select(c => c.Endpoint).Should().Equal(
            FakeSalesServer.OrdersSync, FakeSalesServer.OrdersSync, FakeSalesServer.ShipmentsSync, FakeSalesServer.OrdersSync);
        _labels.HasUnsynced().Should().BeFalse();
    }

    [Fact]
    public async Task XSurumu_NormalApplied_UcustaIptalDamgaliSatirinSurumunuAlir()
    {
        var (_, _, id) = await DamgaliIptalOffAsync();
        var order = Guid.Parse(id);
        await OtherCancellationAsync(order, "uncancel");
        _server.Mode = 0;
        var before = _server.Order(order)!.Version;
        _labels.Uncancel([id]);
        _labels.MarkSyncedBatch([new LabelPushAck(id, Local(id).Revision, before)], 126, _server.LicenseId);
        Duzelt(id);
        _server.OrdersResponse = FakeSalesServer.PushResponseKind.V2BeforeReturns;
        _server.DuringPush = endpoint =>
        {
            if (endpoint == FakeSalesServer.OrdersSync) _labels.MarkCancelled([id], 150, "customer");
        };
        await _svc.SyncOnceAsync();
        _server.DuringPush = null;
        Local(id).SyncedAt.Should().BeNull();
        var version = Local(id).ServerVersion;
        await _svc.SyncOnceAsync();
        _server.Order(order)!.Row.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(150));
        _labels.GetById(id)!.CancelledAt.Should().Be(150);
        version.Should().Be(before + 1);
        Local(id).SyncedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task DamgaliIptal_KayipGeriAlmaOnayi_SevkOncesiYenidenIptalKorunur()
    {
        var (shipments, file, id) = await DamgaliIptalOffAsync();
        var order = Guid.Parse(id);
        var other = AddLabel(100m, printedAt: 100);
        Sql("UPDATE Label SET ShipmentId = @file WHERE Id = @other", new { file, other });
        _labels.Uncancel([id]);
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        var accepted = _server.Order(order)!;
        accepted.Row.CancelledAt.Should().BeNull();
        Local(id).SyncedAt.Should().BeNull();
        _labels.MarkCancelled([id], 130, "customer");
        var queue = new LabelRepository(_db).GetUnsyncedForPush(10);
        queue.Select(r => r.Id).Should().BeEquivalentTo([id, other]);
        var pending = queue.Single(r => r.Id == id);
        pending.ReplayUndo.Should().BeFalse("olağan geri almanın tel öğesi tekrarda değişmez");
        pending.CancelledAt.Should().BeNull();
        pending.CancelledBeforeShipment.Should().BeFalse();
        pending.UndoOperationId.Should().Be(OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), id)
            .GetProperty("undoOperationId").GetGuid());
        var sender = ShipmentSender(shipments);
        await SyncFlushService.DrainSalesAsync(_svc, sender)(default);
        _server.Order(order)!.Row.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(130));
        _labels.GetById(id)!.CancelledAt.Should().Be(130);
        var last = OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), id);
        last.GetProperty("baseVersion").GetInt32().Should().Be(accepted.Version);
        last.GetProperty("cancelledBeforeShipment").GetBoolean().Should().BeTrue();
        Local(id).StockSyncedAt.Should().NotBeNull();

        shipments.Update(shipments.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140, CumulativeAmount = 100m });
        AcilistaHeld(file, 100m);
        await sender.SyncOnceAsync();
        _server.Order(order)!.Row.ShipmentId.Should().BeNull();
        _server.Shipment(Guid.Parse(file))!.Row.CumulativeAmount.Should().Be(100m);
    }

    [Fact]
    public async Task DamgaliIptal_KayipGeriAlmaOnayi_SevkOncesiIptalYeniKomutuEzmez()
    {
        var (shipments, _, id) = await DamgaliIptalOffAsync();
        var order = Guid.Parse(id);
        _labels.Uncancel([id]);
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        var accepted = _server.Order(order)!;
        _labels.MarkCancelled([id], 130, "customer");
        await OtherCancellationAsync(order, "cancel");
        await OtherCancellationAsync(order, "uncancel");
        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(shipments))(default);
        OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), id).GetProperty("baseVersion").GetInt32()
            .Should().Be(accepted.Version);
        _server.Order(order)!.Row.CancelledAt.Should().BeNull();
        _labels.GetById(id)!.CancelledAt.Should().BeNull();
        Local(id).SyncedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task DamgaliIptal_GonderilmemisGeriAlma_SevkOncesiIptaleAraYazimEklemez()
    {
        var (shipments, _, id) = await DamgaliIptalOffAsync();
        _labels.Uncancel([id]);
        _labels.MarkCancelled([id], 130, "customer");
        var count = _server.Calls(FakeSalesServer.OrdersSync).Count;
        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(shipments))(default);
        var only = _server.Calls(FakeSalesServer.OrdersSync).Skip(count).Should().ContainSingle().Which;
        OrderJson(only, id).GetProperty("cancelledBeforeShipment").GetBoolean().Should().BeTrue();
        _server.Order(Guid.Parse(id))!.Row.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(130));
    }

    [Fact]
    public async Task NormalGeriAlma_UcustaYenidenIptal_EsitDegerdeOnaySurumunuAlir()
    {
        var (shipments, file, id) = await IptalliHeldAsync(120, 1000m, printedAt: 100);
        var order = Guid.Parse(id);
        var original = Local(id);
        _labels.Uncancel([id]);
        var hold = _server.Hold(FakeSalesServer.OrdersSync);
        var flight = _svc.SyncOnceAsync();
        try
        {
            await hold.Arrived.WaitAsync(TestPatience.Upper);
            var first = OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), id);
            first.TryGetProperty("replayUndo", out _).Should().BeFalse();
            shipments.Update(shipments.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
            _labels.MarkCancelled([id], 150, "customer");
            await OtherCancellationAsync(order, "uncancel");
            _server.SeedShipment(new FakeSalesServer.ShipmentBody(Guid.Parse(file), _customerId, "shipped", 1000m,
                DateTimeOffset.FromUnixTimeSeconds(100), DateTimeOffset.FromUnixTimeSeconds(110),
                DateTimeOffset.FromUnixTimeSeconds(145)), origin: ReplicaId, derived: true);
        }
        finally { hold.Release(); }
        await flight;
        Local(id).SyncedAt.Should().BeNull();
        Local(id).ServerVersion.Should().Be(original.ServerVersion + 2, "komut ve ardından onaylanan yazım");
        _labels.GetUnsyncedForPush(10).Should().BeEmpty("yalnız sevk sonrası iptal kaldı");

        var sender = ShipmentSender(shipments);
        await SyncFlushService.DrainSalesAsync(_svc, sender)(default);
        await sender.SyncOnceAsync();
        AssertRecancelled(id, 150);
        LastOrder().BaseVersion.Should().Be((int)original.ServerVersion!.Value + 2);
        new CustomerRepository(_db).GetById(_customerId)!.TotalAmount.Should().Be(0m);
    }

    private async Task<(ShipmentRepository Files, string File, string Id)> DamgaliIptalOffAsync()
    {
        var file = Guid.NewGuid().ToString("N");
        var shipments = new ShipmentRepository(_db);
        shipments.Insert(new Shipment(file, _customerId, ShipmentStatus.Held, 100, 110, null, 1000m, SyncedAt: 120));
        var id = AddLabel(1000m, printedAt: 100);
        var order = Guid.Parse(id);
        Sql("UPDATE Label SET ShipmentId = @file WHERE Id = @id", new { file, id });
        await _svc.SyncOnceAsync();
        await OtherCancellationAsync(order, "cancel");
        var cancelled = _server.Order(order)!;
        // Komutun iptalini ve sürümünü görmüş kopya Off'a döner.
        _labels.MarkCancelled([id], cancelled.Row.CancelledAt!.Value.ToUnixTimeSeconds(), "customer");
        _labels.MarkSyncedBatch([new LabelPushAck(id, Local(id).Revision, cancelled.Version)], 125, _server.LicenseId);
        _server.Mode = 0;
        return (shipments, file, id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DamgaliIptal_AraGeriAlmaYanitiKaybolursa_AyniIslemSonIptaliKorur(bool normalFirst)
    {
        var (shipments, file, id) = await DamgaliIptalOffAsync();
        var order = Guid.Parse(id);
        _labels.Uncancel([id]);
        void ShipAndCancel()
        {
            shipments.Update(shipments.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
            _labels.MarkCancelled([id], 150, "customer");
        }
        if (!normalFirst) ShipAndCancel();
        var sentState = Local(id);
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        var accepted = _server.Order(order)!;
        accepted.Row.CancelledAt.Should().BeNull();
        Local(id).Should().Be(sentState);
        if (normalFirst) ShipAndCancel();
        var pending = Local(id);
        await _svc.SyncOnceAsync();
        _labels.GetById(id)!.CancelledAt.Should().Be(150, "yanıt kaybı son iptali silemez");
        Local(id).Should().Be(pending with { ServerVersion = accepted.Version });
        _server.Order(order)!.Version.Should().Be(accepted.Version);
        var sent = _server.Calls(FakeSalesServer.OrdersSync).TakeLast(2)
            .Select(call => OrderJson(call, id).GetProperty("undoOperationId").GetGuid()).ToArray();
        sent[0].Should().NotBeEmpty().And.Be(sent[1]);

        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(shipments))(default);
        _server.Order(order)!.Row.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(150));
        Local(id).SyncedAt.Should().NotBeNull();
        OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), id).TryGetProperty("undoOperationId", out _)
            .Should().BeFalse("son iptal ayrı bir yazım");
    }

    [Fact]
    public async Task NormalGeriAlma_OnayTekrari_AradaDegisenFiyatiOnaylamaz()
    {
        var (_, _, id) = await IptalliHeldAsync(120, 1000m, printedAt: 100);
        _labels.Uncancel([id]);
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        var original = _server.Order(Guid.Parse(id))!;
        using (var write = DbWrite.Begin(_db))
        {
            _labels.UpdatePriceForCorrection(id, 1000m, true, false, false, 800m, 125, write).Should().Be(1);
            write.Commit();
        }
        await _svc.SyncOnceAsync();
        _server.Order(Guid.Parse(id))!.Version.Should().Be(original.Version, "bu yanıt yalnız önceki geri almanın onayı");
        Local(id).SyncedAt.Should().BeNull();
        await _svc.SyncOnceAsync();
        _server.Order(Guid.Parse(id))!.Row.Price.Should().Be(800m);
        Local(id).SyncedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AraGeriAlma_AyniDegeriGorenSonIptal_FiyatKararindanBagimsizdir(bool priceChanged)
    {
        var shipment = Guid.NewGuid();
        var file = shipment.ToString("N");
        var shipments = new ShipmentRepository(_db);
        shipments.Insert(new Shipment(file, _customerId, ShipmentStatus.Held, 100, 110, null, 1000m, SyncedAt: 120));
        var id = AddLabel(1000m, printedAt: 100);
        var order = Guid.Parse(id);
        Sql("UPDATE Label SET ShipmentId = @file WHERE Id = @id", new { file, id });
        _labels.MarkCancelled([id], 120, "customer");
        await _svc.SyncOnceAsync();
        var first = _server.Order(order)!;
        first.Row.CancelledAt.Should().NotBeNull();

        _labels.Uncancel([id]);
        if (priceChanged)
        {
            using var write = DbWrite.Begin(_db);
            _labels.UpdatePriceForCorrection(id, 1000m, true, false, false, 800m, 125, write).Should().Be(1);
            write.Commit();
        }
        shipments.Update(shipments.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        _labels.MarkCancelled([id], 150, "customer");

        await OtherCancellationAsync(order, "uncancel");
        _server.SeedShipment(new FakeSalesServer.ShipmentBody(shipment, _customerId, "shipped", 1000m,
            DateTimeOffset.FromUnixTimeSeconds(100), DateTimeOffset.FromUnixTimeSeconds(110),
            DateTimeOffset.FromUnixTimeSeconds(145)), origin: ReplicaId, derived: true);

        var sent = _server.Calls(FakeSalesServer.OrdersSync).Count;
        var sender = ShipmentSender(shipments);
        await SyncFlushService.DrainSalesAsync(_svc, sender)(default);
        await sender.SyncOnceAsync();
        var saved = _server.Order(order)!;
        saved.Row.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(150),
            "sunucunun geri aldığı iptal ile denemedeki iptal birimi eşit");
        saved.Row.Price.Should().Be(1000m);
        var pushes = _server.Calls(FakeSalesServer.OrdersSync).Skip(sent).ToArray();
        pushes.Should().HaveCount(2);
        OrderJson(pushes[0], id).GetProperty("replayUndo").GetBoolean().Should().BeTrue();
        var final = pushes[1].Orders.Orders!.Single();
        final.BaseVersion.Should().Be(saved.Version - 1);
        final.Price.Should().Be(1000m);
        final.CancelledAt.Should().Be(saved.Row.CancelledAt);
        _labels.GetById(id)!.CancelledAt.Should().Be(150L);
        Local(id).SyncedAt.Should().NotBeNull();
        Local(id).ServerVersion.Should().Be(saved.Version);
        ConflictCount(id).Should().Be(priceChanged ? 1 : 0);
        new CustomerRepository(_db).GetById(_customerId)!.TotalAmount.Should().Be(0m);
        shipments.GetUnsynced().Should().BeEmpty();
    }

    [Fact]
    public async Task GeriAlma_K6FiyatReddi_SonIptalSevktenSonraGider()
    {
        var shipment = Guid.NewGuid();
        var file = shipment.ToString("N");
        var shipments = new ShipmentRepository(_db);
        shipments.Insert(new Shipment(file, _customerId, ShipmentStatus.Held, 100, 110, null, 1000m, SyncedAt: 120));
        var id = AddLabel(1000m, printedAt: 100);
        Sql("UPDATE Label SET ShipmentId = @file WHERE Id = @id", new { file, id });
        await _svc.SyncOnceAsync();

        using (var write = DbWrite.Begin(_db))
        {
            _labels.UpdatePriceForCorrection(id, 1000m, true, false, false, 800m, 125, write).Should().Be(1);
            write.Commit();
        }
        _labels.MarkCancelled([id], 130, "customer");
        _labels.Uncancel([id]);
        shipments.Update(shipments.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        _labels.MarkCancelled([id], 150, "customer");

        // Diğer kopya dosyayı çoktan sevk etti. K6 fiyatı reddeder, iptal birimini kabul eder.
        _server.Mode = 1;
        _server.ModeChangedAt = DateTimeOffset.UtcNow.AddSeconds(1);
        _server.SeedShipment(new FakeSalesServer.ShipmentBody(shipment, _customerId, "shipped", 1000m,
            DateTimeOffset.FromUnixTimeSeconds(100), DateTimeOffset.FromUnixTimeSeconds(110),
            DateTimeOffset.FromUnixTimeSeconds(145)), origin: ReplicaId, derived: true);
        var outcomes = new List<SalesPushOutcome>();
        _svc.PushOutcome += (_, result) => outcomes.Add(result);
        await _svc.SyncOnceAsync();
        outcomes.Should().ContainSingle().Which.Rejected.Should().Equal(new RejectedLabelPush(id, "shipment-shipped"));
        var local = _labels.GetById(id)!;
        local.Price.Should().Be(1000m);
        local.CancelledAt.Should().Be(150);
        local.CancelReason.Should().Be("customer");
        Local(id).SyncedAt.Should().BeNull();
        Local(id).StockSyncedAt.Should().BeNull();
        new CustomerRepository(_db).GetById(_customerId)!.TotalAmount.Should().Be(0m);
        _labels.GetUnsyncedForPush(10).Should().BeEmpty();

        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(shipments))(default);
        var saved = _server.Order(Guid.Parse(id))!.Row;
        saved.Price.Should().Be(1000m);
        saved.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(150));
        saved.ShipmentId.Should().Be(shipment);
        Local(id).SyncedAt.Should().NotBeNull();
        Local(id).StockSyncedAt.Should().NotBeNull();
        outcomes.Should().ContainSingle();
    }

    [Fact]
    public async Task IlkGonderim_BasilmisIptalliSatis_YalnizAraGonderimiIsaretler()
    {
        var file = Guid.NewGuid().ToString("N");
        var shipments = new ShipmentRepository(_db);
        shipments.Insert(new Shipment(file, _customerId, ShipmentStatus.Held, 100, 110, null, 100m));
        var id = AddLabel(printedAt: 110);
        Sql("UPDATE Label SET ShipmentId = @file WHERE Id = @id", new { file, id });
        _labels.MarkCancelled([id], 120, "customer");
        _labels.Uncancel([id]);
        shipments.Update(shipments.GetById(file)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        _labels.MarkCancelled([id], 150, "customer");
        _server.Order(Guid.Parse(id)).Should().BeNull();

        await SyncFlushService.DrainSalesAsync(_svc, ShipmentSender(shipments))(default);

        var orders = _server.Calls(FakeSalesServer.OrdersSync);
        orders.Should().HaveCount(2);
        OrderJson(orders[0], id).TryGetProperty("replayUndo", out var replay).Should().BeTrue();
        replay.GetBoolean().Should().BeTrue();
        orders[0].Orders.Orders!.Single().PrintedAt.Should().NotBeNull();
        orders[0].Orders.Orders!.Single().CancelledAt.Should().BeNull();
        OrderJson(orders[1], id).TryGetProperty("replayUndo", out _).Should().BeFalse();
        _server.Order(Guid.Parse(id))!.Row.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(150));
        Local(id).SyncedAt.Should().NotBeNull();
    }

    private async Task<(ShipmentRepository Files, string File, string Id)> IptalliHeldAsync(long cancelledAt, decimal price = 100m, long? printedAt = null)
    {
        var shipment = Guid.NewGuid().ToString("N");
        var shipments = new ShipmentRepository(_db);
        shipments.Insert(new Shipment(shipment, _customerId, ShipmentStatus.Held, 100, 110, null, price, SyncedAt: 120));
        var id = AddLabel(price, printedAt: printedAt);
        Sql("UPDATE Label SET ShipmentId = @shipment WHERE Id = @id", new { shipment, id });
        _labels.MarkCancelled([id], cancelledAt, "customer");
        await _svc.SyncOnceAsync();
        return (shipments, shipment, id);
    }

    [Fact]
    public async Task AyniSaniyedeGeriAlSevkEtYenidenIptal_SonIptalinSirasiniGonderir()
    {
        var (shipments, shipment, id) = await IptalliHeldAsync(140);
        var first = OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), id);
        first.GetProperty("cancelledBeforeShipment").GetBoolean().Should().BeTrue();
        first.TryGetProperty("cancelledAfterShipment", out _).Should().BeFalse();

        _labels.Uncancel([id]);
        shipments.Update(shipments.GetById(shipment)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        _labels.MarkCancelled([id], 140, "customer");
        var pending = Local(id);
        new ShipmentRepository(_db).GetUnsynced().Should().BeEmpty("sevk, geri alma onayını bekler");
        shipments.GetUnsynced(1).Should().BeEmpty();
        _server.LoseNextResponse(FakeSalesServer.OrdersSync);
        await _svc.SyncOnceAsync();
        _server.Order(Guid.Parse(id))!.Row.CancelledAt.Should().BeNull();
        Local(id).Should().Be(pending, "yanıt kaybı geri almayı kuyruktan düşürmez");
        shipments.GetUnsynced().Should().BeEmpty();

        var undo = new LabelRepository(_db).GetUnsyncedForPush(10).Should().ContainSingle().Which;
        undo.CancelledAt.Should().BeNull();
        undo.CancelReason.Should().BeNull();
        undo.CancelledAfterShipment.Should().BeFalse();
        await _svc.SyncOnceAsync();
        var version = _server.Order(Guid.Parse(id))!.Version;
        Local(id).Should().Be(pending with { ServerVersion = version }, "ara onay son iptali onaylamaz");
        _labels.GetById(id)!.CancelledAt.Should().Be(140);
        _labels.GetUnsyncedForPush(10).Should().BeEmpty();
        var file = shipments.GetUnsynced().Should().ContainSingle().Which;
        shipments.MarkSynced(shipment, 150, file.Revision);
        await _svc.SyncOnceAsync();
        var last = OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Last(), id);
        last.TryGetProperty("cancelledBeforeShipment", out _).Should().BeFalse();
        last.GetProperty("cancelledAfterShipment").GetBoolean().Should().BeTrue();
        last.GetProperty("baseVersion").GetInt32().Should().Be(version);
        Local(id).SyncedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task GeriAlma_UcustaYenidenIptal_AraOnayYalnizSevkiSerbestBirakir()
    {
        var (shipments, shipment, id) = await IptalliHeldAsync(130);
        _labels.Uncancel([id]);
        shipments.Update(shipments.GetById(shipment)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        shipments.GetUnsynced().Should().BeEmpty("geri alma henüz gitmedi");
        _labels.MarkCancelled([id], 150, "customer");

        _server.DuringPush = endpoint =>
        {
            if (endpoint != FakeSalesServer.OrdersSync) return;
            _labels.Uncancel([id]);
            _labels.MarkCancelled([id], 160, "customer");
        };
        await _svc.SyncOnceAsync();
        _server.DuringPush = null;
        shipments.GetUnsynced().Should().ContainSingle().Which.Id.Should().Be(shipment);
        _labels.GetUnsyncedForPush(10).Should().BeEmpty("etkin durum onaylandı, iptal sevki bekler");
        _labels.GetById(id)!.CancelledAt.Should().Be(160);
        Local(id).SyncedAt.Should().BeNull();
        var other = AddLabel();
        await _svc.SyncOnceAsync();
        Local(other).SyncedAt.Should().NotBeNull();
        Local(id).SyncedAt.Should().BeNull();
        var file = shipments.GetUnsynced().Should().ContainSingle().Which;
        shipments.MarkSynced(shipment, 170, file.Revision);
        await _svc.SyncOnceAsync();
        _server.Order(Guid.Parse(id))!.Row.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(160));
        using var db = _db.Open();
        db.ExecuteScalar<int>("SELECT COUNT(*) FROM Settings WHERE Key LIKE 'push-attempt:%'")
            .Should().Be(0);
    }

    [Theory]
    [InlineData("ignored", "unit-stamped", "price")]
    [InlineData("ignored", "unit-stamped", "cancel")]
    [InlineData("rejected", "order-returned", "cancel")]
    [InlineData("rejected", "session-released", "cancel")]
    [InlineData("rejected", "shipment-shipped", "cancel")]
    public async Task GeriAlma_KismiOnay_SonIptaliYalnizIptalBirimiReddedildiyseDusurur(
        string status, string reason, string ignored)
    {
        var (shipments, shipment, id) = await IptalliHeldAsync(130);
        _labels.Uncancel([id]);
        shipments.Update(shipments.GetById(shipment)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        _labels.MarkCancelled([id], 150, "customer");

        // Kabul bayrağı olmayan yanıtta da Current ile birlikte Current.Version alınır.
        var firstVersion = Local(id).ServerVersion;
        string[] ignoredUnits = reason == "shipment-shipped" ? ["price", "cancel"] : [ignored];
        _server.OrderVerdicts[Guid.Parse(id)] = new(status, reason, ignoredUnits,
            current => ignored == "cancel" ? current : current with { Price = 80m, CancelledAt = null, CancelReason = null });
        await _svc.SyncOnceAsync();
        var file = shipments.GetUnsynced().Should().ContainSingle().Which;
        if (ignored == "cancel")
        {
            _labels.GetById(id)!.CancelledAt.Should().Be(130, "sunucu önceki iptali korudu");
            Local(id).SyncedAt.Should().NotBeNull();
            return;
        }

        _labels.GetById(id)!.Price.Should().Be(80m);
        _labels.GetById(id)!.CancelledAt.Should().Be(150);
        Local(id).SyncedAt.Should().BeNull();
        Local(id).StockSyncedAt.Should().BeNull();
        _labels.GetUnsyncedForPush(10).Should().BeEmpty();
        shipments.MarkSynced(shipment, 160, file.Revision);
        var last = _labels.GetUnsyncedForPush(10).Should().ContainSingle().Which;
        last.CancelledAfterShipment.Should().BeTrue();
        last.CancelledAt.Should().Be(150);
        last.Price.Should().Be(80m);
        last.ServerVersion.Should().Be(firstVersion + 1);
        last.ServerVersion.Should().Be(_server.Order(Guid.Parse(id))!.Version);
    }

    [Fact]
    public async Task OnceSevkSonraIptal_SevkOnaylanmadanIptalGitmez()
    {
        var shipment = Guid.NewGuid().ToString("N");
        var shipments = new ShipmentRepository(_db);
        shipments.Insert(new Shipment(shipment, _customerId, ShipmentStatus.Held, 100, 110, null, 100m, SyncedAt: 120));
        var id = AddLabel();
        Sql("UPDATE Label SET ShipmentId = @shipment WHERE Id = @id", new { shipment, id });
        await _svc.SyncOnceAsync();
        shipments.Update(shipments.GetById(shipment)! with { Status = ShipmentStatus.Shipped, ShippedAt = 140 });
        _labels.MarkCancelled([id], 150, "customer");
        var other = AddLabel();
        await _svc.SyncOnceAsync();

        Local(id).SyncedAt.Should().BeNull();
        _server.Order(Guid.Parse(id))!.Row.CancelledAt.Should().BeNull();
        Local(other).SyncedAt.Should().NotBeNull("bekleyen sevk diğer etiketleri durdurmaz");
        shipments.MarkSynced(shipment, 160, shipments.GetById(shipment)!.Revision);
        await _svc.SyncOnceAsync();
        _server.Order(Guid.Parse(id))!.Row.CancelledAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(150));
        Local(id).SyncedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task V2_govdesi_zarfi_ve_her_v2_alanini_dogru_cevirir()
    {
        var parent = AddLabel(250m, "A7", printedAt: 1_760_000_150L);
        var backup = AddLabel(240m, "A7");
        var shipment = Guid.NewGuid().ToString("N");
        var product = Guid.NewGuid().ToString("N");
        const string batch = "00000000000000aa0123456789abcdef";
        Sql(@"UPDATE Label SET ParentLabelId = @parent, IsBackupPromoted = 1, IsTentativeBackup = 1, ShipmentId = @shipment,
                     PrintedAt = 1760000200, PrintBatchId = @batch, PrintSeq = 3, PriceCorrectedAt = 1760000300,
                     PaidPrice = 260.5, ProductId = @product, CancelledAt = 1760000400, CancelReason = 'vazgeçti'
              WHERE Id = @backup", new { parent, shipment, batch, product, backup });

        await _svc.SyncOnceAsync();

        _server.Faults.Should().BeEmpty("sunucu zarfı ve biçimi kabul etmeli");
        var call = _server.Calls(FakeSalesServer.OrdersSync).Single();
        var root = call.Json;
        root.GetProperty("replicaId").GetGuid().Should().Be(ReplicaId);
        root.GetProperty("protocol").GetInt32().Should().Be(2);
        root.GetProperty("seenMode").GetInt32().Should().Be(0);
        root.GetProperty("format").GetInt32().Should().Be(2);
        root.GetProperty("catalogAware").GetBoolean().Should().BeTrue();

        var o = OrderJson(call, backup);
        o.GetProperty("sessionId").GetGuid().Should().Be(Guid.Parse(_sessionId));
        o.GetProperty("baseVersion").ValueKind.Should().Be(JsonValueKind.Null, "hiç onaylanmamış satır");
        o.GetProperty("parentOrderId").GetGuid().Should().Be(Guid.Parse(parent));
        o.GetProperty("shipmentId").GetGuid().Should().Be(Guid.Parse(shipment));
        o.GetProperty("productId").GetGuid().Should().Be(Guid.Parse(product));
        o.GetProperty("printBatchId").GetString().Should().Be(batch);
        o.GetProperty("printSeq").GetInt32().Should().Be(3);
        o.GetProperty("printedAt").GetDateTimeOffset().Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_760_000_200L));
        o.GetProperty("priceCorrectedAt").GetDateTimeOffset().Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_760_000_300L));
        o.GetProperty("cancelledAt").GetDateTimeOffset().Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_760_000_400L));
        o.GetProperty("paidPrice").GetDecimal().Should().Be(260.5m);
        o.GetProperty("price").GetDecimal().Should().Be(240m);
        o.GetProperty("isTentativeBackup").GetBoolean().Should().BeTrue();
        o.GetProperty("isBackupPromoted").GetBoolean().Should().BeTrue();

        var p = OrderJson(call, parent);
        p.GetProperty("parentOrderId").ValueKind.Should().Be(JsonValueKind.Null);
        p.GetProperty("shipmentId").ValueKind.Should().Be(JsonValueKind.Null,
            "bağsız etiketin boş bağı da bir değerdir (K4, mod Off)");
        p.GetProperty("printBatchId").ValueKind.Should().Be(JsonValueKind.Null);

        var stored = _server.Order(Guid.Parse(backup))!;
        stored.OriginReplicaId.Should().Be(ReplicaId);
        stored.Row.PrintBatchId.Should().Be(batch);
    }

    [Fact]
    public async Task Sunucu_sinirini_asan_basis_kimligi_bos_gider_parti_dusmez()
    {
        var id = AddLabel();
        Sql("UPDATE Label SET PrintBatchId = @batch, PrintSeq = 1, PrintedAt = 1760000200 WHERE Id = @id",
            new { id, batch = new string('a', 41) });

        await _svc.SyncOnceAsync();

        _server.Faults.Should().BeEmpty("uzun kimlik partinin tamamını 400'e düşürürdü");
        OrderJson(_server.Calls(FakeSalesServer.OrdersSync).Single(), id)
            .GetProperty("printBatchId").ValueKind.Should().Be(JsonValueKind.Null);
        Local(id).SyncedAt.Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IletimOnayi_Iptal_GeriAl_TekBekleyen(bool yanitKaybi)
    {
        var pid = Guid.NewGuid().ToString("N");
        var vid = Guid.NewGuid().ToString("N");
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(Path.GetTempPath(), $"stok-{Guid.NewGuid():N}.db");

        // Her adımda dosyayı, depoları ve gönderim servisini yeniden aç.
        void Degistir(Action<LabelRepository> edit)
        {
            using var db = new InMemorySqlite(path);
            edit(new LabelRepository(db));
        }

        async Task Gonder()
        {
            using var db = new InMemorySqlite(path);
            var svc = new SessionOrderSyncService(Api(), new SessionRepository(db), new LabelRepository(db),
                _license, TestSalesEnvelope.For(db, _license), new HandoverGate(), new SalesPushApply(db), _clock, _log);
            await svc.SyncOnceAsync();
        }

        void Kontrol(int adet, int kuyruk, long? onay = null)
        {
            using var db = new InMemorySqlite(path);
            var repo = new LabelRepository(db);
            new StockBalanceProvider(new StockBalanceRepository(db), repo)
                .ForProduct(pid).For(vid).Should().Be(20 - adet);
            repo.GetPendingStockDeltas(pid).Sum(d => d.PendingCount).Should().Be(adet);
            repo.GetUnsynced().Should().HaveCount(kuyruk);
            using var c = db.Open();
            c.QuerySingle<(long?, string?)>("SELECT StockSyncedAt, StockWaitLicenseId FROM Label WHERE Id=@id", new { id })
                .Should().Be((onay, onay.HasValue ? _server.LicenseId.ToString("N") : null));
        }

        try
        {
            // Göç öncesi sahipsiz satış. Mod Off'ta tek onay kaynağı orders/sync.
            using (var db = new InMemorySqlite(path))
            {
                new MigrationRunner(db, EmbeddedMigrationScripts.UpTo(49)).Run();
                new SessionRepository(db).Insert(_sessions.GetById(_sessionId)!);
                InsertCustomerOn049(db);
                new StockBalanceRepository(db).ApplyPage([new CatalogStockBalance(pid, vid, 20)],
                    new StockCursor(DateTimeOffset.UnixEpoch, Guid.NewGuid()));
            }
            using (var db = new InMemorySqlite(path))
            {
                new StockBalanceRepository(db).GetForProduct(pid).Should().Equal(new CatalogStockBalance(pid, vid, 20));
                using var c = db.Open();
                c.Execute("""
                    INSERT INTO Label (Id, SessionId, CustomerId, Platform, Username, MessageText, Code, Price, AddedAt,
                                       ProductId, ProductVariantId)
                    SELECT @id, @session, Id, Platform, Username, '', 'A12', 150, @now, @pid, @vid FROM Customer
                    """, new { id, session = _sessionId, now = _clock.Now, pid, vid });
                new MigrationRunner(db).Run();
            }
            Kontrol(1, 1);
            if (yanitKaybi)
            {
                _server.LoseNextResponse(FakeSalesServer.OrdersSync);
                await Gonder();
                _server.Order(Guid.Parse(id)).Should().NotBeNull();
                Kontrol(1, 1);
                _clock.Now += 300;
            }

            _server.DuringPush = endpoint =>
            {
                if (endpoint != FakeSalesServer.OrdersSync) return;
                _clock.Now += 7;
                _license.CurrentLicenseKey = _server.SecondLisans;
            };
            await Gonder();
            var ack = _clock.Now;
            Kontrol(1, 0, ack);
            _server.DuringPush = null;
            _license.CurrentLicenseKey = _server.Lisans;
            _clock.Now += 300;
            Degistir(repo => repo.UpdatePrice(id, 120));
            Kontrol(1, 1, ack);
            await Gonder();
            Kontrol(1, 0, ack);
            Degistir(repo => repo.MarkPrinted([id], _clock.Now));
            Kontrol(1, 1, ack);
            await Gonder();
            Kontrol(1, 0, ack);

            _server.Offline = true;
            Degistir(repo => repo.MarkCancelled([id], _clock.Now, CancelReasonCodes.Customer));
            Kontrol(1, 1);
            Degistir(repo => repo.Uncancel([id]));
            Kontrol(1, 1);
            _server.Offline = false;
            await Gonder();
            Kontrol(1, 0, _clock.Now);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ── onay ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Applied_onayi_SyncedAt_StockSyncedAt_ve_ServerVersioni_yazar_sonraki_gonderimin_baseVersioni_olur()
    {
        var id = AddLabel();
        var before = Local(id);

        await _svc.SyncOnceAsync();

        var acked = Local(id);
        acked.SyncedAt.Should().Be(_clock.Now);
        acked.StockSyncedAt.Should().Be(_clock.Now);
        acked.ServerVersion.Should().Be(0, "sunucu eklemede sürüm 0 bildirir");
        acked.Revision.Should().Be(before.Revision, "onay kuyruğa almaz (DM8)");

        _labels.MarkPrintedBatch(new[] { (id, 1) }, 1_760_000_500L, "0000000000000001ffffffffffffffff");
        await _svc.SyncOnceAsync();

        var second = _server.Calls(FakeSalesServer.OrdersSync)[^1];
        OrderJson(second, id).GetProperty("baseVersion").GetInt32().Should().Be(0,
            "baseVersion = son applied onayının sürümü");
        Local(id).ServerVersion.Should().Be(1);
        _server.Order(Guid.Parse(id))!.Version.Should().Be(1);
    }

    [Fact]
    public async Task ServerVersion_yazimi_kuyruga_almaz_sonraki_turda_istek_gitmez()
    {
        var id = AddLabel();
        await _svc.SyncOnceAsync();
        var acked = Local(id);

        acked.ServerVersion.Should().NotBeNull();
        _labels.HasUnsynced().Should().BeFalse("ServerVersion hiçbir tetikleyici listesinde değil (DM8)");
        await _svc.SyncOnceAsync();
        _server.Calls(FakeSalesServer.OrdersSync).Should().ContainSingle("kuyruk boş: ikinci tur etiket göndermez");
        Local(id).Should().Be(acked);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task Applied_satirda_sunucunun_farkli_kargo_bagi_yalniz_mod_Onda_onayla_ayni_islemde_yazilir(
        int localMode, bool written)
    {
        // K4 mod On: push kargo bağını almaz, bağ sunucunundur; applied yanıtı sunucudaki bağı taşır (§5.2). Mod Off'ta
        // bağın yazıcısı bu bilgisayardır: yanıttaki farklı bağ yazılmaz (sunucunun değeri ignored + current ile gelir).
        var id = AddLabel();
        var stale = Guid.NewGuid().ToString("N");
        Sql("UPDATE Label SET ShipmentId = @stale WHERE Id = @id", new { stale, id });
        await _svc.SyncOnceAsync();
        var server = Guid.NewGuid();                                            // başka bilgisayarın komutu bağladı
        _server.SeedOrder(_server.Order(Guid.Parse(id))!.Row with { ShipmentId = server }, version: 7);
        _server.Mode = 1;
        // Sahte sunucu W2-12'den beri K4'ü uygular: mod On'da farklı bağ taşıyan v2 satırını ignored + current ile
        // yanıtlar. Bu test istemcinin APPLIED yanıtındaki farklı bağı ele alışını sınar; yanıt zorlanır.
        _server.OrderVerdicts[Guid.Parse(id)] = new FakeSalesServer.OrderVerdict("applied", null, []);
        Sql("UPDATE SalesSyncState SET Mode = @localMode WHERE Id = 1", new { localMode });
        Sql("UPDATE Label SET Price = 120 WHERE Id = @id", new { id });             // canlı yayında yerel düzenleme
        var revision = Local(id).Revision;

        (await _svc.SyncOnceAsync()).OrdersPushed.Should().Be(1);

        Scalar<string?>("SELECT ShipmentId FROM Label WHERE Id = @id", new { id })
            .Should().Be(written ? server.ToString("N") : stale);
        var row = Local(id);
        row.SyncedAt.Should().NotBeNull();
        row.Revision.Should().Be(revision, "bağ guard altında yazılır: kuyruğa almaz (DM8)");
        row.ServerVersion.Should().Be(_server.Order(Guid.Parse(id))!.Version);
        _labels.HasUnsynced().Should().BeFalse();
    }

    private T Scalar<T>(string sql, object? args = null)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<T>(sql, args)!;
    }

    [Fact]
    public async Task Ucusta_degisen_satira_hicbir_sey_yazilmaz_sonraki_tur_yeniden_gonderir()
    {
        var id = AddLabel();
        var pid = Guid.NewGuid().ToString("N");
        Sql("UPDATE Label SET ProductId=@pid WHERE Id=@id", new { id, pid });
        var cancelled = false;
        _server.DuringPush = endpoint =>
        {
            if (endpoint != FakeSalesServer.OrdersSync || cancelled) return;
            cancelled = true;
            _labels.MarkCancelled(new[] { id }, 1_760_000_600L, "uçuşta");
        };

        await _svc.SyncOnceAsync();

        var afterFirst = Local(id);
        afterFirst.SyncedAt.Should().BeNull("uçuştaki iptal onayla ezilmemeli (F05)");
        afterFirst.StockSyncedAt.Should().BeNull();
        Scalar<string?>("SELECT StockWaitLicenseId FROM Label WHERE Id=@id", new { id }).Should().BeNull();
        afterFirst.ServerVersion.Should().Be(0, "sunucu bu gönderimi uyguladı: sürümü yazılır, onay yazılmaz");

        await _svc.SyncOnceAsync();

        var calls = _server.Calls(FakeSalesServer.OrdersSync);
        calls.Should().HaveCount(2);
        OrderJson(calls[1], id).GetProperty("cancelledAt").GetDateTimeOffset()
            .Should().Be(DateTimeOffset.FromUnixTimeSeconds(1_760_000_600L));
        OrderJson(calls[1], id).GetProperty("baseVersion").GetInt32().Should().Be(0);
        var final = Local(id);
        final.SyncedAt.Should().NotBeNull();
        final.StockSyncedAt.Should().Be(_clock.Now);
        Scalar<string?>("SELECT StockWaitLicenseId FROM Label WHERE Id=@id", new { id })
            .Should().Be(_server.LicenseId.ToString("N"));
        _labels.GetPendingStockDeltas(pid).Should().Equal(new PendingStockDelta(pid, null, 1));
        final.ServerVersion.Should().Be(1);
        _server.Order(Guid.Parse(id))!.Row.CancelledAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Ucusta_yeniden_duzenlenen_satirda_applied_surumu_kaybolmaz_sonraki_gonderim_guncel_baseVersionla_gider()
    {
        // Sunucu P1'i uyguladı, Version v → v+1. HTTP uçarken operatör satırı yeniden düzenledi: F05 onayı yazmaz,
        // ama v+1 bu istemcinin kendi yazımının sonucudur. Sürüm de yazılmasaydı P2 baseVersion = v ile giderdi;
        // damgalı birimde (K2/K4: disable sonrası Off'a dönmüş lisans, force-end sonrası sahip) sunucu onu bayat sayar,
        // birimi ignored + current ile döner ve operatörün ikinci düzenlemesi sessizce geri alınırdı.
        var id = AddLabel();
        await _svc.SyncOnceAsync();
        Local(id).ServerVersion.Should().Be(0, "ön koşul");
        Sql("UPDATE Label SET Price = 120 WHERE Id = @id", new { id });       // P1'in düzenlemesi
        var armed = true;
        _server.DuringPush = endpoint =>
        {
            if (endpoint != FakeSalesServer.OrdersSync || !armed) return;
            armed = false;
            _labels.MarkCancelled(new[] { id }, 1_760_000_600L, "uçuşta");  // P1 uçarken ikinci düzenleme
        };

        await _svc.SyncOnceAsync();

        _server.Order(Guid.Parse(id))!.Version.Should().Be(1, "ön koşul: sunucu P1'i uyguladı");
        var afterFirst = Local(id);
        afterFirst.SyncedAt.Should().BeNull("uçuştaki iptal onayla ezilmez (F05)");
        afterFirst.ServerVersion.Should().Be(1, "sunucunun bu gönderimle ilerlemiş sürümü kaybolmaz");

        await _svc.SyncOnceAsync();

        OrderJson(_server.Calls(FakeSalesServer.OrdersSync)[^1], id).GetProperty("baseVersion").GetInt32()
            .Should().Be(1, "P2 sunucunun güncel sürümüyle gider; damgalı birimde bayat sayılmaz");
        Local(id).ServerVersion.Should().Be(2);
        Local(id).SyncedAt.Should().NotBeNull();
        _server.Order(Guid.Parse(id))!.Row.CancelledAt.Should().NotBeNull();
    }

    [Fact]
    public void Applied_onayi_surumu_geri_goturmez()
    {
        // Sürüm, satır onaylanmasa da yazıldığı için (yukarıdaki test) yazım tekdüze olmalı: daha yeni bir sürümü
        // (ignored current'ı ya da geri doldurma) eski bir onay ezmesin; ezseydi sonraki gönderim bayat giderdi.
        var id = AddLabel();
        var revision = Local(id).Revision;

        _labels.MarkSyncedBatch(new[] { new LabelPushAck(id, revision, 5) }, _clock.Now, _server.LicenseId).Should().Be(1);
        _labels.MarkSyncedBatch(new[] { new LabelPushAck(id, revision, 3) }, _clock.Now, _server.LicenseId).Should().Be(1);

        Local(id).ServerVersion.Should().Be(5);
    }

    [Theory]
    [InlineData("v1-listesi")]
    [InlineData("bos-liste")]
    public async Task Eski_sunucunun_yaniti_bugunku_gibi_onaylanir_surum_yazilmaz(string response)
    {
        _server.OrdersResponse = response == "v1-listesi"
            ? FakeSalesServer.PushResponseKind.V1List
            : FakeSalesServer.PushResponseKind.EmptyList;
        var a = AddLabel();
        var b = AddLabel(150m, "B2");

        var result = await _svc.SyncOnceAsync();

        result.OrdersPushed.Should().Be(2);
        foreach (var id in new[] { a, b })
        {
            Local(id).SyncedAt.Should().NotBeNull("eski sunucu: bugünkü gibi onay");
            Local(id).ServerVersion.Should().BeNull("eski sunucu sürüm bildirmez");
        }
        _labels.HasUnsynced().Should().BeFalse();
        _log.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Yok_sayilan_ve_reddedilen_satira_sunucunun_degeri_uygulanir_surumuyle_onaylanir_sayisi_gunluge_duser()
    {
        // W1-08 geçiş dönemini kapattı: ignored/rejected artık sürümsüz onaylanmaz; current uygulanır (ayrıntılar
        // SessionOrderSyncPushOutcomeTests ve SalesPushApplyTests).
        var ignored = AddLabel();
        var rejected = AddLabel(150m, "B2");
        var applied = AddLabel(175m, "C3");
        var pid = Guid.NewGuid().ToString("N");
        Sql("UPDATE Label SET ProductId=@pid", new { pid });
        await _svc.SyncOnceAsync();
        foreach (var id in new[] { ignored, rejected, applied }) Local(id).ServerVersion.Should().Be(0);

        _labels.MarkCancelled(new[] { ignored, rejected, applied }, 1_760_000_700L, "örnek");
        _server.OrderVerdicts[Guid.Parse(ignored)] = new("ignored", "unit-stamped", new[] { "cancel" });
        _server.OrderVerdicts[Guid.Parse(rejected)] = new("rejected", "session-released", new[] { "cancel" });

        _clock.Now += 30;
        await _svc.SyncOnceAsync();

        Scalar<int>("SELECT COUNT(*) FROM Label WHERE StockWaitLicenseId=@owner AND StockSyncedAt=@now",
            new { owner = _server.LicenseId.ToString("N"), now = _clock.Now }).Should().Be(3);
        _labels.GetPendingStockDeltas(pid).Should().Equal(new PendingStockDelta(pid, null, 3));

        Local(ignored).SyncedAt.Should().NotBeNull();
        Local(rejected).SyncedAt.Should().NotBeNull();
        Local(ignored).ServerVersion.Should().Be(1, "sunucunun güncel sürümü (current.Version)");
        Local(rejected).ServerVersion.Should().Be(0);
        Local(applied).ServerVersion.Should().Be(1);
        CancelledAt(ignored).Should().BeNull("sunucu iptali tutmadı: yerel değer sunucununkine döner");
        CancelledAt(rejected).Should().BeNull();
        CancelledAt(applied).Should().Be(1_760_000_700L);
        _labels.HasUnsynced().Should().BeFalse("uygulama kuyruğa almaz (DM8)");
        _log.Warnings.Should().ContainSingle()
            .Which.Message.Should().Contain("1 etiket yok sayıldı").And.Contain("1 etiket reddedildi");
    }

    private long? CancelledAt(string id)
    {
        using var c = _db.Open();
        return c.ExecuteScalar<long?>("SELECT CancelledAt FROM Label WHERE Id = @id", new { id });
    }

    // ── iade kuralının sürüm kapısı (iade planı G15) ───────────────────────

    /// <summary>
    /// İade kuralı açık lisansın sunucusu güncel olmayan masaüstünün oturum ve etiket gönderimini 409
    /// <c>client-update-required</c> ile reddeder: etiket onaylanmaz (<c>SyncedAt</c>, <c>StockSyncedAt</c> ve sürüm boş),
    /// kuyrukta kalır, her tur yeniden dener. Masaüstü güncellenince aynı etiket yeniden gönderilir ve onaylanır.
    /// </summary>
    [Fact]
    public async Task GuncellemeGerekli_KuyrukVeImlecKorunur()
    {
        var id = AddLabel(printedAt: 1_760_000_150L);
        var revision = Local(id).Revision;
        _server.RequireClientUpdate(FakeSalesServer.SessionsSync, FakeSalesServer.OrdersSync);

        for (var round = 0; round < 2; round++)
            await _svc.SyncOnceAsync();

        _server.Calls(FakeSalesServer.OrdersSync).Should().HaveCount(2, "her tur yeniden dener");
        _server.Order(Guid.Parse(id)).Should().BeNull("sunucu hiçbir şey yazmadı");
        Local(id).Should().Be(new LocalRow(null, null, null, revision), "409'da etiket onaylanmaz");
        _labels.HasUnsynced().Should().BeTrue("etiket kuyrukta kalır");

        _server.ClientUpdated();
        await _svc.SyncOnceAsync();

        _server.Calls(FakeSalesServer.OrdersSync)[^1].Orders.Orders!.Select(o => o.Id.ToString("N"))
            .Should().Equal(id);
        _server.Order(Guid.Parse(id)).Should().NotBeNull();
        Local(id).SyncedAt.Should().NotBeNull();
        Local(id).ServerVersion.Should().NotBeNull();
        _labels.HasUnsynced().Should().BeFalse();
    }

    // ── gönderim kapısı ────────────────────────────────────────────────────

    [Fact]
    public async Task Eszamanli_turlar_tek_kapidan_gecer_sunucu_ayni_anda_tek_orders_sync_gorur()
    {
        var ids = Enumerable.Range(0, 250).Select(_ => AddLabel()).ToHashSet();
        var hold = _server.Hold(FakeSalesServer.OrdersSync);

        var tours = Enumerable.Range(0, 3).Select(_ => Task.Run(() => _svc.SyncOnceAsync())).ToList();
        await hold.Arrived.WaitAsync(TestPatience.Upper);
        await Task.Delay(300);
        _server.Calls(FakeSalesServer.OrdersSync).Should().ContainSingle("öbür turlar kapıda bekler");

        hold.Release();
        await Task.WhenAll(tours).WaitAsync(TestPatience.Upper);

        _server.MaxInFlight(FakeSalesServer.OrdersSync).Should().Be(1);
        var sent = _server.Calls(FakeSalesServer.OrdersSync)
            .SelectMany(c => c.Orders.Orders!.Select(o => o.Id.ToString("N"))).ToList();
        sent.Should().OnlyHaveUniqueItems("aynı parti iki kez gitmez");
        sent.Should().BeEquivalentTo(ids);
        _labels.HasUnsynced().Should().BeFalse();
    }

    [Fact]
    public async Task Kapiyi_beklerken_iptal_edilen_tur_kapi_ona_verilse_de_birakir_ve_girmez()
    {
        // CancellationTokenSource.Cancel önce bayrağı kurar, sonra geri çağrıları koşar; SemaphoreSlim'in bekleyeni
        // listeden ancak iş havuzunda çıkar. O arada gelen Release (kapıdaki turun bitişi) kapıyı iptal edilmiş
        // bekleyene verir: kapanışın payı dolduktan sonra bir tur daha giderdi.
        for (var i = 0; i < 50; i++)
        {
            using var gate = new SemaphoreSlim(0, 1);
            using var cts = new CancellationTokenSource();
            var enter = SessionOrderSyncService.EnterGateAsync(gate, cts.Token);
            using var releaseOnCancel = cts.Token.Register(() => gate.Release());
            cts.Cancel();

            await FluentActions.Awaiting(() => enter).Should().ThrowAsync<OperationCanceledException>();
            gate.CurrentCount.Should().Be(1, "kapı iptal edilmiş bekleyende kalmaz");
        }
    }

    [Fact]
    public async Task Kapanis_gonderimi_kapidaki_turu_beklerken_butcesinde_biter_kapidan_vazgecer()
    {
        AddLabel();
        var hold = _server.Hold(FakeSalesServer.OrdersSync);
        var tour = Task.Run(() => _svc.SyncOnceAsync());
        await hold.Arrived.WaitAsync(TestPatience.Upper);
        var lateLabel = AddLabel(150m, "B2");                                  // kapanışın göndereceği

        var flush = new SyncFlushService(new[]
        {
            new FlushStep("oturum ve etiket", SyncFlushService.Drain(async ct =>
            {
                var r = await _svc.SyncOnceAsync(ct);
                return r.SessionsPushed + r.OrdersPushed;
            })),
        });
        var sw = Stopwatch.StartNew();
        await flush.FlushAsync(TimeSpan.FromSeconds(1)).WaitAsync(TestPatience.Upper);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "kapanış bütçesi kesin");

        hold.Release();
        await tour.WaitAsync(TestPatience.Upper);
        await Task.Delay(200);
        Local(lateLabel).SyncedAt.Should().BeNull(
            "kapanışın turu kapıyı beklerken belirteci dinler: bütçe dolunca vazgeçer, sonradan gönderim yapmaz");
        _server.Calls(FakeSalesServer.OrdersSync).Should().ContainSingle();
    }

    // ── canlı yol ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Sunucu_orders_synci_tutarken_canli_yol_beklemez_ucusta_yazilan_etiket_sonraki_turda_gider()
    {
        var queued = AddLabel();
        var toCancel = AddLabel(150m, "B2");
        var toPrint = AddLabel(175m, "C3");
        await _svc.SyncOnceAsync();
        var hold = _server.Hold(FakeSalesServer.OrdersSync);
        using var fallback = new CancellationTokenSource(TestPatience.Upper);
        fallback.Token.Register(hold.Release);                     // sunucu en çok üst sınır kadar tutar

        var flying = AddLabel(200m, "D4");                         // uçacak satır
        var tour = Task.Run(() => _svc.SyncOnceAsync());
        await hold.Arrived.WaitAsync(TestPatience.Upper);

        var labelService = new LabelService(_labels,
            new CustomerService(new CustomerRepository(_db), _sessions, _labels, _clock), _db, _clock);
        var sw = Stopwatch.StartNew();
        var added = labelService.Add(_sessionId, new ChatMessage(Guid.NewGuid().ToString("N"), "tiktok", null,
            "ornek_alici", "Örnek Alıcı", null, "E5 alıyorum", 1_760_000_800L, Array.Empty<string>()), 120m, "E5");
        var addMs = sw.ElapsedMilliseconds;
        sw.Restart();
        labelService.MarkPrintedAndRecord(new[] { toPrint, flying });
        var printMs = sw.ElapsedMilliseconds;
        sw.Restart();
        labelService.Cancel(new[] { toCancel }, "vazgeçti");
        var cancelMs = sw.ElapsedMilliseconds;

        tour.IsCompleted.Should().BeFalse("ön koşul: canlı yazımlar sırasında orders/sync uçuştaydı");
        addMs.Should().BeLessThan(1000);
        printMs.Should().BeLessThan(1000);
        cancelMs.Should().BeLessThan(1000);

        hold.Release();
        await tour.WaitAsync(TestPatience.Upper);
        Local(flying).SyncedAt.Should().BeNull("uçuşta basılan satır onayla ezilmez (F05)");

        await _svc.SyncOnceAsync();

        _server.Order(Guid.Parse(added.Id)).Should().NotBeNull("uçuşta yazılan etiket sonraki turda gider");
        _server.Order(Guid.Parse(flying))!.Row.PrintedAt.Should().NotBeNull();
        _server.Order(Guid.Parse(toPrint))!.Row.PrintedAt.Should().NotBeNull();
        _server.Order(Guid.Parse(toCancel))!.Row.CancelledAt.Should().NotBeNull();
        _server.Order(Guid.Parse(queued))!.Row.CancelledAt.Should().BeNull();
        _labels.HasUnsynced().Should().BeFalse();
    }

    [Fact]
    public async Task Cevrimdisi_tur_hata_firlatmaz_etiketler_bekler_canli_yazim_etkilenmez()
    {
        var id = AddLabel();
        _server.Offline = true;

        for (var i = 0; i < 5; i++)
            (await _svc.SyncOnceAsync()).Should().Be(default(SessionOrderSyncService.SyncResult));

        Local(id).SyncedAt.Should().BeNull();
        var labelService = new LabelService(_labels,
            new CustomerService(new CustomerRepository(_db), _sessions, _labels, _clock), _db, _clock);
        var sw = Stopwatch.StartNew();
        labelService.Cancel(new[] { id }, "vazgeçti");
        sw.ElapsedMilliseconds.Should().BeLessThan(1000);

        _server.Offline = false;
        await _svc.SyncOnceAsync();
        _server.Order(Guid.Parse(id))!.Row.CancelledAt.Should().NotBeNull("bağlantı gelince bekleyen etiket gider");
    }

    // ── zarf ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Kopya_kimligi_bozuksa_gonderim_durmaz_v1_govdesi_gider_hata_gunluge_duser()
    {
        Sql("UPDATE _meta SET ReplicaId = 'bozuk' WHERE Id = 1");
        var id = AddLabel();

        await _svc.SyncOnceAsync();
        await _svc.SyncOnceAsync();

        _server.Faults.Should().BeEmpty();
        var root = _server.Calls(FakeSalesServer.OrdersSync).Single().Json;
        foreach (var field in new[] { "replicaId", "protocol", "seenMode", "format" })
            root.TryGetProperty(field, out _).Should().BeFalse($"v1 gövdesi {field} taşımaz");
        Local(id).SyncedAt.Should().NotBeNull("v1 yanıtı bugünkü gibi onaylanır");
        _envelopeLog.Entries.Where(e => e.Level == LogLevel.Error).Should().ContainSingle(
            "kimlik sorunu seri başına bir kez Error");
    }

    [Fact]
    public async Task Geri_yuklemeden_sonra_hello_state_ve_kip_adimi_olana_kadar_tur_atlanir()
    {
        new ReplicaIdentityRepository(_db).SetPendingPreviousReplicaId(Guid.NewGuid());
        var id = AddLabel();

        var skipped = await _svc.SyncOnceAsync();

        skipped.Should().Be(default(SessionOrderSyncService.SyncResult));
        _server.PushCalls.Should().BeEmpty("§8.7: önceki kimlik sunucuya gitmeden hiçbir gönderim yok");
        Local(id).SyncedAt.Should().BeNull();

        _envelope.MarkHelloSucceeded(_server.Lisans, ReplicaId);
        await _svc.SyncOnceAsync();
        _server.PushCalls.Should().BeEmpty("W2-10 (§8.7): hello yetmez — state ve kip adımı da beklenir");

        _envelope.MarkStateSucceeded(_server.Lisans, ReplicaId);
        _envelope.MarkModeRefreshed(_server.Lisans, ReplicaId);
        await _svc.SyncOnceAsync();

        _server.Calls(FakeSalesServer.SessionsSync).Should().ContainSingle();
        _server.Calls(FakeSalesServer.OrdersSync).Single().Json.GetProperty("replicaId").GetGuid().Should().Be(ReplicaId);
        Local(id).SyncedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Oturumlar_v2_zarfi_ve_makine_adiyla_gider_bitmis_bos_kuyruklu_oturum_devredilir()
    {
        _sessions.End(_sessionId, 1_760_000_900L);

        await _svc.SyncOnceAsync();

        _server.Faults.Should().BeEmpty();
        var root = _server.Calls(FakeSalesServer.SessionsSync).Single().Json;
        root.GetProperty("replicaId").GetGuid().Should().Be(ReplicaId);
        root.GetProperty("protocol").GetInt32().Should().Be(2);
        root.GetProperty("seenMode").GetInt32().Should().Be(0);
        var item = root.GetProperty("sessions").EnumerateArray().Single();
        item.GetProperty("machineName").GetString().Should().Be(_envelope.MachineName);
        item.GetProperty("release").GetBoolean().Should().BeTrue("etiket kuyruğu boş (M2)");
        item.TryGetProperty("unsentLabelCount", out _).Should().BeFalse();
        var session = _sessions.GetById(_sessionId)!;
        session.SyncedAt.Should().NotBeNull();
        session.ReleasedAt.Should().NotBeNull();
        session.Authority.Should().Be(StreamSessionAuthority.Local, "mod Off: Authority yazılmaz");
    }

    [Fact]
    public async Task Kopya_kimligi_bozuksa_oturum_v1_govdesiyle_gider_devir_alanlari_yazilmaz()
    {
        Sql("UPDATE _meta SET ReplicaId = 'bozuk' WHERE Id = 1");
        _sessions.End(_sessionId, 1_760_000_900L);
        AddLabel();

        await _svc.SyncOnceAsync();

        _server.Faults.Should().BeEmpty("v1 gövdesi v2 öğe alanı taşımaz");
        var root = _server.Calls(FakeSalesServer.SessionsSync)[0].Json;
        foreach (var field in new[] { "replicaId", "protocol", "seenMode" })
            root.TryGetProperty(field, out _).Should().BeFalse();
        var item = root.GetProperty("sessions").EnumerateArray().Single();
        foreach (var field in new[] { "release", "machineName", "unsentLabelCount" })
            item.TryGetProperty(field, out _).Should().BeFalse($"v1 öğesi {field} taşımaz");
        _sessions.GetById(_sessionId)!.SyncedAt.Should().NotBeNull("sunucu v1 kapanışını bugünkü gibi devreder");
    }
}
