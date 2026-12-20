using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Licensing;

public sealed class SalesSyncQueueReportTests : IDisposable
{
    private readonly InMemorySqlite _db = new();
    private readonly string _license = Guid.NewGuid().ToString("N");
    private readonly string _device = Guid.NewGuid().ToString("N");
    private readonly ServiceProvider _services;
    private readonly LicenseApiClient _client;
    private JsonElement _report;

    public SalesSyncQueueReportTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Options.Create(new LicensingOptions { ServerBaseUrl = "https://example.invalid" }));
        services.AddSingleton(new SyncOutboxRepository(_db));
        OrderDeck.App.AppHost.AddLicensingHttpClients(services);
        services.AddHttpClient(nameof(LicenseApiClient)).ConfigurePrimaryHttpMessageHandler(() =>
            new FakeHttpMessageHandler(async request =>
            {
                _report = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync());
                return FakeHttpMessageHandler.Json(200, """{"status":"active"}""");
            }));
        _services = services.BuildServiceProvider();
        _client = _services.GetRequiredService<LicenseApiClient>();
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    private async Task<bool?> ReportAsync(bool heartbeat = false)
    {
        if (heartbeat) await _client.HeartbeatAsync(new HeartbeatRequest(_license, _device));
        else await _client.ValidateAsync(new ValidateRequest(_license, _device));
        return _report.TryGetProperty("salesSyncQueueEmpty", out var empty) && empty.ValueKind != JsonValueKind.Null
            ? empty.GetBoolean() : null;
    }

    private void CompleteBackfills()
    {
        var cursors = new SyncCursorRepository(_db);
        var replica = new ReplicaIdentityRepository(_db).GetReplicaId();
        cursors.Upsert(SalesBackfillCursor.Name, _license, SalesBackfillCursor.Completed.Encode(), lastId: replica);
        cursors.Upsert(PaymentHistoryCursor.Name, _license, PaymentHistoryCursor.Completed.Encode(), lastId: replica);
    }

    [Fact]
    public async Task SatisKuyrugu_YalnizTumGonderimlerOnaylanincaBos()
    {
        new MigrationRunner(_db).Run();
        CompleteBackfills();
        (await ReportAsync()).Should().BeTrue();

        var cursors = new SyncCursorRepository(_db);
        var customers = new CustomerRepository(_db);
        var customer = Guid.NewGuid().ToString("N");
        customers.Insert(new Customer(customer, "tiktok", customer, null, null, 1, 1, false, null, null, 0, 0m, null, null, null));
        (await ReportAsync()).Should().BeFalse("müşteri henüz gitmedi");
        cursors.Upsert(WpfCustomerProjectionSyncService.CursorName, _license, seq: customers.GetById(customer)!.SyncSeq);
        (await ReportAsync()).Should().BeTrue();

        var sessions = new SessionRepository(_db);
        var session = Guid.NewGuid().ToString("N");
        sessions.Insert(new StreamSession(session, null, 100, null, ["tiktok"], null));
        (await ReportAsync()).Should().BeFalse("canlı oturum da bekliyor");
        sessions.MarkSynced(session, 101, sessions.GetById(session)!.Revision);
        (await ReportAsync()).Should().BeTrue();

        var labels = new LabelRepository(_db);
        var label = Guid.NewGuid().ToString("N");
        labels.Insert(new Label(label, session, customer, "tiktok", customer, "ürün", null, 1000m, 110, null));
        (await ReportAsync()).Should().BeFalse("etiket bekliyor");
        labels.MarkSynced(label, 111, labels.GetById(label)!.Revision, Guid.NewGuid());
        (await ReportAsync()).Should().BeTrue();

        var shipments = new ShipmentRepository(_db);
        var file = Guid.NewGuid().ToString("N");
        shipments.Insert(new Shipment(file, customer, ShipmentStatus.Shipped, 120, null, 130, 1000m));
        (await ReportAsync()).Should().BeFalse("sevk bekliyor");
        shipments.MarkSynced(file, 131, shipments.GetById(file)!.Revision);
        (await ReportAsync()).Should().BeTrue();

        var payments = new PaymentRepository(_db);
        var payment = Guid.NewGuid().ToString("N");
        payments.Insert(new Payment(payment, customer, 1000m, 140, Guid.NewGuid().ToString("N"), null,
            PaymentStatus.Pending, 140, 140, null, null, null, null));
        (await ReportAsync()).Should().BeFalse("dekont bekliyor");
        payments.MarkSynced(payment, 141);
        (await ReportAsync()).Should().BeTrue();

        var records = new PendingPaymentRecordRepository(_db);
        records.Enqueue(payment, PendingPaymentRecordKinds.Finish, "{}", 150);
        (await ReportAsync()).Should().BeFalse("ödeme kaydı bekliyor");
        records.Delete(payment);
        (await ReportAsync()).Should().BeTrue();

        using (var conn = _db.Open()) conn.Execute("UPDATE SalesSyncState SET Mode = 1 WHERE Id = 1");
        var commands = new PendingSalesCommandRepository(_db);
        var command = Guid.NewGuid().ToString("N");
        commands.Enqueue(command, PendingSalesCommandKinds.Cancel, "{}", [label], 160).Should().BeTrue();
        (await ReportAsync(heartbeat: true)).Should().BeFalse("iptal komutu bekliyor");
        commands.Delete(command);
        (await ReportAsync(heartbeat: true)).Should().BeTrue();
    }

    [Fact]
    public async Task GeriDoldurma_AyniLisansVeKopyaninTamamlanmisImlecleriniIster()
    {
        new MigrationRunner(_db).Run();
        var cursors = new SyncCursorRepository(_db);
        var replica = new ReplicaIdentityRepository(_db).GetReplicaId();
        (await ReportAsync()).Should().BeFalse("geri doldurma henüz başlamadı");
        cursors.Upsert(PaymentHistoryCursor.Name, _license, PaymentHistoryCursor.Completed.Encode(), lastId: replica);
        cursors.Upsert(SalesBackfillCursor.Name, Guid.NewGuid().ToString("N"), SalesBackfillCursor.Completed.Encode(), lastId: replica);
        (await ReportAsync()).Should().BeFalse("diğer lisansın onayı yetmez");
        cursors.Upsert(SalesBackfillCursor.Name, _license, SalesBackfillCursor.Completed.Encode(), lastId: Guid.NewGuid());
        (await ReportAsync()).Should().BeFalse("yedekten dönen eski kopyanın onayı yetmez");
        cursors.Upsert(SalesBackfillCursor.Name, _license, new SalesBackfillCursor(SalesBackfillPhase.Done, 0).Encode(), lastId: replica);
        (await ReportAsync()).Should().BeFalse("onarım ya da tamamlanma onayı bekleniyor");
        CompleteBackfills();
        (await ReportAsync()).Should().BeTrue();
        cursors.Upsert(PaymentHistoryCursor.Name, _license, PaymentHistoryCursor.Done.Encode(), lastId: replica);
        (await ReportAsync()).Should().BeFalse("ödeme geçmişi geri doldurması bitmedi");
    }

    [Fact]
    public async Task GeriYukleme_OncekiKopyaBildirimiOnayBeklerkenBosDegil()
    {
        new MigrationRunner(_db).Run();
        CompleteBackfills();
        var identity = new ReplicaIdentityRepository(_db);
        var previous = Guid.NewGuid();
        identity.SetPendingPreviousReplicaId(previous);
        (await ReportAsync()).Should().BeFalse("sales/hello önceki kopyayı henüz bildirmedi");
        identity.ClearPendingPreviousReplicaId(previous).Should().BeTrue();
        (await ReportAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task YerelOkumaHatasi_LisansDogrulamasiniDurdurmazVeBosBildirmez()
    {
        // Şema henüz yok. Sunucu yine de doğrulama isteğini almalı.
        (await ReportAsync()).Should().BeNull();
        _report.GetProperty("hardwareFingerprint").GetString().Should().Be(_device);
    }
}
