using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Licensing;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.ViewModels;

/// <summary>
/// Coverage for <see cref="CustomerDetailViewModel"/> — the dialog viewmodel
/// behind the customer-info popup. Focuses on the surface that doesn't require
/// a live WPF dispatcher: <c>Load</c>, the session-scoped vs lifetime label
/// switch, notes persistence, and the CanCancel/CanUncancel selection
/// predicates that drive the cancel/uncancel buttons.
///
/// The Cancel/Uncancel commands themselves open <c>Views.Drawers.CancelLabelDrawer</c>
/// / <c>Views.Drawers.BackupTransferDrawer</c> and need a drawer service (not given
/// here, so they return early); those paths stay covered by manual smoke +
/// the integration of <see cref="LabelService.Cancel"/> /
/// <see cref="LabelService.Uncancel"/> which are exercised in
/// <see cref="LabelServiceTests"/>-style core tests.
/// </summary>
public class CustomerDetailViewModelTests
{
    private sealed record Harness(
        InMemorySqlite Db,
        CustomerRepository Customers,
        LabelRepository Labels,
        LabelService LabelService,
        GiveawayRepository Giveaways,
        SessionRepository Sessions,
        StreamSessionService SessionService,
        Mock<IClock> Clock,
        CustomerDetailViewModel Vm);

    private sealed class WriteLockHookDb(InMemorySqlite db) : IDbConnectionFactory
    {
        public Action? AfterNextBegin { get; set; }
        public Action? AfterNextClose { get; set; }

        public IDbConnection Open()
        {
            var inner = db.Open();
            if (AfterNextClose is { } afterClose)
            {
                AfterNextClose = null;
                ((System.Data.Common.DbConnection)inner).StateChange += (_, e) =>
                {
                    if (e.CurrentState == ConnectionState.Closed) afterClose();
                };
            }
            if (AfterNextBegin is not { } afterBegin) return inner;

            var connection = new Mock<IDbConnection>();
            connection.SetupGet(c => c.State).Returns(() => inner.State);
            connection.Setup(c => c.CreateCommand()).Returns(inner.CreateCommand);
            connection.Setup(c => c.Dispose()).Callback(inner.Dispose);
            connection.Setup(c => c.BeginTransaction()).Returns(() =>
            {
                var transaction = inner.BeginTransaction();
                AfterNextBegin = null;
                afterBegin();
                return transaction;
            });
            return connection.Object;
        }
    }

    private static Harness Build(bool withShipments = false, IDrawerService? drawers = null,
        Func<InMemorySqlite, IDbConnectionFactory>? wrapCustomerDb = null, ILogger<CustomerDetailViewModel>? log = null)
    {
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();

        var clock = new Mock<IClock>();
        clock.Setup(c => c.UnixNow()).Returns(2_000L);

        var sessionRepo  = new SessionRepository(db);
        var customerRepo = new CustomerRepository(wrapCustomerDb?.Invoke(db) ?? db);
        var labelRepo    = new LabelRepository(db);
        var giveawayRepo = new GiveawayRepository(db);

        var customerSvc  = new CustomerService(customerRepo, sessionRepo, labelRepo, clock.Object);
        var sessionSvc   = new StreamSessionService(sessionRepo, clock.Object);
        var labelSvc     = new LabelService(labelRepo, customerSvc, db, clock.Object);

        // Test'lerde LicenseApiClient kullanılmıyor — balance section sadece
        // UI binding. Stub client (her çağrı boş response / no-op) yeterli.
        // Network call yapmaz çünkü test'ler hiçbir noktada balance reload tetiklemiyor.
        var stubHttp = new HttpClient(new StubHandler()) { BaseAddress = new Uri("https://stub") };
        var api = new LicenseApiClient(stubHttp, new LicenseTokenStore());
        var shipmentRepo = withShipments ? new ShipmentRepository(db) : null;
        var shipmentSvc = shipmentRepo is null ? null : new ShipmentService(shipmentRepo, labelRepo, customerRepo,
            new OrderDeck.Core.Settings.ShippingSettingsProvider(new SalesSyncStateRepository(db), new OrderDeck.Core.Settings.AppSettings()),
            () => 2_000L);
        var vm = new CustomerDetailViewModel(customerRepo, labelRepo, labelSvc, giveawayRepo, sessionSvc, api,
            drawers: drawers, shipments: shipmentRepo, log: log, shipmentService: shipmentSvc);
        return new Harness(db, customerRepo, labelRepo, labelSvc, giveawayRepo,
                           sessionRepo, sessionSvc, clock, vm);
    }

    private static Customer SeedCustomer(Harness h, string id = "c1",
        string username = "alice", string platform = "instagram",
        string? displayName = "Alice", string? notes = null,
        bool blacklisted = false, string? blacklistReason = null,
        int totalLabels = 0, decimal totalAmount = 0m,
        long firstSeen = 100, long lastSeen = 200, long? blacklistedAt = null)
    {
        var c = new Customer(id, platform, username, displayName, null,
                             firstSeen, lastSeen, blacklisted, blacklistReason, notes,
                             totalLabels, totalAmount, blacklistedAt, null, null);
        h.Customers.Insert(c);
        return c;
    }

    private static StreamSession SeedActiveSession(Harness h, string sessionId = "s-active")
    {
        var s = new StreamSession(sessionId, "Live", 50, null, new[] { "instagram" }, null);
        h.Sessions.Insert(s);
        return s;
    }

    private static void SeedLabel(Harness h, string id, string customerId, string sessionId,
        decimal price = 100m, long addedAt = 110, long? printedAt = 115,
        long? cancelledAt = null, string? cancelReason = null)
    {
        var lbl = new Label(id, sessionId, customerId, "instagram", "alice",
                            "alıyorum", null, price, addedAt, printedAt,
                            cancelledAt, cancelReason);
        h.Labels.Insert(lbl);
        if (cancelledAt is long ca)
            h.Labels.MarkCancelled(new[] { id }, ca, cancelReason ?? "test");
    }

    // ─── Load ────────────────────────────────────────────────────────────────

    [Fact]
    public void Load_returns_false_for_unknown_customer()
    {
        var h = Build();

        var ok = h.Vm.Load("does-not-exist");

        ok.Should().BeFalse();
        h.Vm.Username.Should().Be("",
            "VM properties stay at their initial defaults when load fails");
    }

    [Fact]
    public void Load_populates_summary_fields_from_repository()
    {
        var h = Build();
        SeedCustomer(h, id: "c1", username: "alice", displayName: "Alice Y.",
                     notes: "VIP", totalLabels: 4, totalAmount: 480m,
                     firstSeen: 1_700_000_000, lastSeen: 1_700_300_000);

        var ok = h.Vm.Load("c1");

        ok.Should().BeTrue();
        h.Vm.Username.Should().Be("alice");
        h.Vm.Platform.Should().Be("instagram");
        h.Vm.DisplayName.Should().Be("Alice Y.");
        h.Vm.NotesEdit.Should().Be("VIP");
        h.Vm.TotalLabelsPrinted.Should().Be(4);
        h.Vm.TotalAmount.Should().Be(480m);
        h.Vm.IsBlacklisted.Should().BeFalse();
        h.Vm.FirstSeenLabel.Should().NotBeNullOrEmpty();
        h.Vm.LastSeenLabel.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Load_blacklisted_customer_sets_blacklist_fields()
    {
        var h = Build();
        SeedCustomer(h, blacklisted: true, blacklistReason: "spam",
                     blacklistedAt: 1_700_000_500);

        h.Vm.Load("c1").Should().BeTrue();

        h.Vm.IsBlacklisted.Should().BeTrue();
        h.Vm.BlacklistReason.Should().Be("spam");
        h.Vm.BlacklistedAtLabel.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Load_with_null_notes_sets_NotesEdit_to_empty_string()
    {
        var h = Build();
        SeedCustomer(h, notes: null);

        h.Vm.Load("c1").Should().BeTrue();

        h.Vm.NotesEdit.Should().Be("",
            "the bound TextBox cannot show a null — VM normalizes to empty string");
    }

    [Fact]
    public async Task Alici_odemeli_diger_uyede_aciksa_kartta_gorunur_iptal_yazmaz()
    {
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        drawers.Setup(d => d.ShowAsync("Alıcı ödemeli işaretini kaldır", It.IsAny<Func<Drawer, object>>()))
            .ReturnsAsync(false).Verifiable();
        var h = Build(drawers: drawers.Object);
        using var db = h.Db;
        var instagram = SeedCustomer(h, id: Guid.NewGuid().ToString("N"), username: Guid.NewGuid().ToString("N"),
            displayName: null);
        var tiktok = SeedCustomer(h, id: Guid.NewGuid().ToString("N"), username: Guid.NewGuid().ToString("N"),
            platform: "tiktok", displayName: null);
        var group = Guid.NewGuid().ToString("N");
        h.Customers.SetGroupId(instagram.Id, group);
        h.Customers.SetGroupId(tiktok.Id, group);
        h.Customers.SetRecipientPaysActive(tiktok.Id, true);

        h.Vm.Load(instagram.Id).Should().BeTrue();
        h.Vm.RecipientPaysActive.Should().BeTrue();
        h.Vm.ClearRecipientPaysCommand.CanExecute(null).Should().BeTrue();
        await h.Vm.ClearRecipientPaysCommand.ExecuteAsync(null);

        drawers.Verify();
        h.Customers.GetById(instagram.Id)!.RecipientPaysActive.Should().BeFalse();
        h.Customers.GetById(tiktok.Id)!.RecipientPaysActive.Should().BeTrue();
        h.Vm.RecipientPaysActive.Should().BeTrue();
        h.Vm.RecipientPaysMessage.Should().BeNull();
    }

    [Fact]
    public void Alici_odemeli_yalniz_silinmis_uyede_aciksa_kartta_gorunmez()
    {
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        var h = Build(drawers: drawers.Object);
        using var db = h.Db;
        var live = SeedCustomer(h);
        var purged = SeedCustomer(h, id: "c2", platform: "tiktok");
        var group = Guid.NewGuid().ToString("N");
        h.Customers.SetGroupId(live.Id, group);
        h.Customers.SetGroupId(purged.Id, group);
        h.Customers.SetRecipientPaysActive(purged.Id, true);
        using (var c = db.Open())
            c.Execute("UPDATE Customer SET PurgedAt = 1 WHERE Id = @Id", new { purged.Id });

        h.Vm.Load(live.Id).Should().BeTrue();

        h.Vm.RecipientPaysActive.Should().BeFalse();
        h.Vm.ClearRecipientPaysCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Bankadan_acilan_kart_onay_beklerken_kapsam_degistiyse_isareti_kaldirmaz()
    {
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        drawers.Setup(d => d.ShowAsync("Alıcı ödemeli işaretini kaldır", It.IsAny<Func<Drawer, object>>()))
            .Returns(confirmation.Task).Verifiable();
        var h = Build(drawers: drawers.Object);
        using var db = h.Db;
        var customer = SeedCustomer(h);
        h.Customers.SetRecipientPaysActive(customer.Id, true);
        var before = h.Customers.GetById(customer.Id)!.SyncSeq;
        var scopeCurrent = true;
        h.Vm.Load(customer.Id, isBankScopeCurrent: () => scopeCurrent).Should().BeTrue();

        var pending = h.Vm.ClearRecipientPaysCommand.ExecuteAsync(null);
        drawers.Verify();
        scopeCurrent = false;
        confirmation.SetResult(true);
        await pending;

        var stored = h.Customers.GetById(customer.Id)!;
        stored.RecipientPaysActive.Should().BeTrue();
        stored.SyncSeq.Should().Be(before);
        h.Vm.RecipientPaysMessage.Should().Contain("Banka");
    }

    [Fact]
    public async Task Bankadan_acilan_kart_yazma_kilidi_alinirken_kapsam_degistiyse_isareti_kaldirmaz()
    {
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        WriteLockHookDb? hook = null;
        var h = Build(drawers: drawers.Object, wrapCustomerDb: db => hook = new WriteLockHookDb(db));
        using var db = h.Db;
        var customer = SeedCustomer(h);
        h.Customers.SetRecipientPaysActive(customer.Id, true);
        var before = h.Customers.GetById(customer.Id)!.SyncSeq;
        var scopeCurrent = true;
        var checkedInsideWrite = false;
        h.Vm.Load(customer.Id, isBankScopeCurrent: () => scopeCurrent, isBankScopeCurrentOnWrite: _ =>
        {
            checkedInsideWrite = WriteScopeGuard.ActiveScope == nameof(DbWrite);
            return scopeCurrent;
        }).Should().BeTrue();
        drawers.Setup(d => d.ShowAsync("Alıcı ödemeli işaretini kaldır", It.IsAny<Func<Drawer, object>>()))
            .Callback(() => hook!.AfterNextBegin = () => scopeCurrent = false)
            .ReturnsAsync(true).Verifiable();

        await h.Vm.ClearRecipientPaysCommand.ExecuteAsync(null);

        drawers.Verify();
        scopeCurrent.Should().BeFalse();
        checkedInsideWrite.Should().BeTrue();
        var stored = h.Customers.GetById(customer.Id)!;
        stored.RecipientPaysActive.Should().BeTrue();
        stored.SyncSeq.Should().Be(before);
        h.Vm.RecipientPaysActive.Should().BeTrue();
        h.Vm.RecipientPaysMessage.Should().Be("Banka kapsamı değişti. Müşteri kartını yeniden açın.");
    }

    [Fact]
    public void Acik_kart_senkronla_gelen_temizligi_ve_birlesmeyi_duzenlemeleri_korumali_gosterir()
    {
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        var h = Build(drawers: drawers.Object);
        using var db = h.Db;
        var live = SeedCustomer(h, id: Guid.NewGuid().ToString("N"), notes: "ilk not");
        var joined = SeedCustomer(h, id: Guid.NewGuid().ToString("N"), platform: "tiktok");
        var group = Guid.NewGuid().ToString("N");
        h.Customers.SetGroupId(live.Id, group);
        h.Customers.SetRecipientPaysActive(live.Id, true);
        var session = SeedActiveSession(h);
        SeedLabel(h, "l1", live.Id, session.Id);

        h.Vm.Load(live.Id).Should().BeTrue();
        h.Vm.RecipientPaysActive.Should().BeTrue();
        h.Vm.Identities.Should().ContainSingle();
        h.Vm.NotesEdit = "kaydedilmemiş not";
        var selected = h.Vm.Labels.Single();
        h.Vm.SelectedLabels.Add(selected);

        var sync = new CustomerSyncRepository(db);
        var local = sync.GetForPush(0, 10).Single(row => row.Id == live.Id);
        var changed = local.Fields.RecipientPaysChangedAt!.Value + 1;
        sync.ApplyServerCustomer(new(live.Id, live.Platform, live.Username, false,
            new CustomerSyncState { RecipientPaysActive = false, RecipientPaysChangedAt = changed }), 0, 100)
            .Should().Be(FeedApplyResult.Updated);
        sync.ApplyServerCustomer(new(joined.Id, joined.Platform, joined.Username, false,
            new CustomerSyncState { GroupId = group, GroupIdChangedAt = changed }), 0, 100)
            .Should().Be(FeedApplyResult.Updated);

        h.Vm.RefreshRecipientPays();

        h.Vm.RecipientPaysActive.Should().BeFalse();
        h.Vm.ClearRecipientPaysCommand.CanExecute(null).Should().BeFalse();
        h.Vm.Identities.Should().BeEquivalentTo(new[] { $"Instagram: {live.Username}", $"TikTok: {joined.Username}" });
        h.Vm.NotesEdit.Should().Be("kaydedilmemiş not");
        h.Vm.SelectedLabels.Should().ContainSingle().Which.Should().BeSameAs(selected);
        h.Customers.GetById(live.Id)!.Notes.Should().Be("ilk not");
    }

    [Fact]
    public async Task Kaldirma_onayi_acilmadan_isaret_kalktiysa_kart_tazelenir()
    {
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        var h = Build(drawers: drawers.Object);
        using var db = h.Db;
        var customer = SeedCustomer(h, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), displayName: null);
        h.Customers.SetRecipientPaysActive(customer.Id, true);
        h.Vm.Load(customer.Id).Should().BeTrue();
        h.Customers.SetRecipientPaysActive(customer.Id, false);
        var before = h.Customers.GetById(customer.Id)!.SyncSeq;

        await h.Vm.ClearRecipientPaysCommand.ExecuteAsync(null);

        drawers.VerifyNoOtherCalls();
        h.Vm.RecipientPaysActive.Should().BeFalse();
        h.Vm.RecipientPaysMessage.Should().BeNull();
        h.Customers.GetById(customer.Id)!.SyncSeq.Should().Be(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Kaldirma_oncesi_grup_degistiginde_gorunmeyen_uyenin_isareti_yeni_onaya_kadar_korunur(bool duringRefresh)
    {
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        WriteLockHookDb? hook = null;
        var h = Build(drawers: drawers.Object, wrapCustomerDb: db => hook = new WriteLockHookDb(db));
        using var db = h.Db;
        var instagram = SeedCustomer(h, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), displayName: null);
        var tiktok = SeedCustomer(h, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), "tiktok", displayName: null);
        var group = Guid.NewGuid().ToString("N");
        h.Customers.SetGroupId(tiktok.Id, group);
        h.Customers.SetRecipientPaysActive(instagram.Id, true);
        h.Customers.SetRecipientPaysActive(tiktok.Id, true);
        h.Vm.Load(instagram.Id, isBankScopeCurrent: () => true).Should().BeTrue();
        var shown = new List<string[]>();
        drawers.Setup(d => d.ShowAsync("Alıcı ödemeli işaretini kaldır", It.IsAny<Func<Drawer, object>>()))
            .Callback(() => shown.Add(h.Vm.Identities.ToArray()))
            .ReturnsAsync(true);

        var sync = new CustomerSyncRepository(db);
        var changed = sync.GetForPush(0, 10).Max(row => row.Fields.RecipientPaysChangedAt)!.Value + 1;
        var before = Flags();
        FeedApplyResult? applied = null;
        // Eski akışta ilk bağlantı GetById'den sonra, GetPaymentPerson'dan önce kapanıyordu.
        hook!.AfterNextClose = () => applied = sync.ApplyServerCustomer(
            new(instagram.Id, instagram.Platform, instagram.Username, false,
                new CustomerSyncState { GroupId = group, GroupIdChangedAt = changed }), 0, 100);
        if (duringRefresh) h.Vm.RefreshRecipientPays();
        h.Vm.Identities.Should().Equal($"Instagram: {instagram.Username}");

        await h.Vm.ClearRecipientPaysCommand.ExecuteAsync(null);

        applied.Should().Be(FeedApplyResult.Updated);
        Flags().Should().Equal(before);
        if (duringRefresh) shown.Should().BeEmpty();
        else shown.Should().ContainSingle().Which.Should().Equal($"Instagram: {instagram.Username}");
        var current = new[] { $"Instagram: {instagram.Username}", $"TikTok: {tiktok.Username}" };
        h.Vm.Identities.Should().Equal(current);
        h.Vm.RecipientPaysMessage.Should().Contain("yeniden onaylayın");
        h.Vm.ClearRecipientPaysCommand.CanExecute(null).Should().BeTrue();

        await h.Vm.ClearRecipientPaysCommand.ExecuteAsync(null);

        shown.Should().HaveCount(duringRefresh ? 1 : 2);
        shown.Last().Should().Equal(current);
        h.Customers.GetById(instagram.Id)!.RecipientPaysActive.Should().BeFalse();
        h.Customers.GetById(tiktok.Id)!.RecipientPaysActive.Should().BeFalse();
        h.Vm.RecipientPaysMessage.Should().BeNull();

        (string, bool, long?, long)[] Flags() => sync.GetForPush(0, 10)
            .Select(row => (row.Id, row.Fields.RecipientPaysActive, row.Fields.RecipientPaysChangedAt, row.SyncSeq))
            .ToArray();
    }

    [Fact]
    public async Task Alici_odemeli_kart_gunluklerine_ham_anahtar_ve_hata_metni_girmez()
    {
        var log = new CapturingLogger<CustomerDetailViewModel>();
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        drawers.Setup(d => d.ShowAsync("Alıcı ödemeli işaretini kaldır", It.IsAny<Func<Drawer, object>>()))
            .ReturnsAsync(true);
        var h = Build(drawers: drawers.Object, log: log);
        using var db = h.Db;
        var id = $"Yerel/Alıcı+{Guid.NewGuid():N}";
        SeedCustomer(h, id, Guid.NewGuid().ToString("N"), displayName: null);
        h.Customers.SetRecipientPaysActive(id, true);
        var fail = false;
        h.Vm.Load(id, isBankScopeCurrent: () => fail ? throw new InvalidOperationException(id) : true).Should().BeTrue();

        fail = true;
        h.Vm.RefreshRecipientPays();
        await h.Vm.ClearRecipientPaysCommand.ExecuteAsync(null);
        fail = false;
        await h.Vm.ClearRecipientPaysCommand.ExecuteAsync(null);

        h.Customers.GetById(id)!.RecipientPaysActive.Should().BeFalse();
        log.Entries.Select(entry => entry.Level).Should().Equal(LogLevel.Debug, LogLevel.Warning, LogLevel.Information);
        foreach (var entry in log.Entries)
            entry.Full.Should().NotContain(id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Eski_kaldirma_onayi_yeni_uye_isaretini_silmez(bool alreadyActive)
    {
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        drawers.SetupSequence(d => d.ShowAsync("Alıcı ödemeli işaretini kaldır", It.IsAny<Func<Drawer, object>>()))
            .Returns(confirmation.Task)
            .ReturnsAsync(true);
        var h = Build(drawers: drawers.Object);
        using var db = h.Db;
        var instagram = SeedCustomer(h, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), displayName: null);
        var tiktok = SeedCustomer(h, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), "tiktok", displayName: null);
        var group = Guid.NewGuid().ToString("N");
        h.Customers.SetGroupId(instagram.Id, group);
        h.Customers.SetGroupId(tiktok.Id, group);
        h.Customers.SetRecipientPaysActive(instagram.Id, true);
        if (alreadyActive) h.Customers.SetRecipientPaysActive(tiktok.Id, true);
        h.Vm.Load(instagram.Id).Should().BeTrue();

        var pending = h.Vm.ClearRecipientPaysCommand.ExecuteAsync(null);
        drawers.Verify(d => d.ShowAsync("Alıcı ödemeli işaretini kaldır", It.IsAny<Func<Drawer, object>>()), Times.Once());

        // İkinci PC'den aynı değerin daha yeni damgası da gelebilir.
        var sync = new CustomerSyncRepository(db);
        var changed = sync.GetForPush(0, 10).Max(row => row.Fields.RecipientPaysChangedAt)!.Value + 1;
        sync.ApplyServerCustomer(new(tiktok.Id, tiktok.Platform, tiktok.Username, false,
            new CustomerSyncState { RecipientPaysActive = true, RecipientPaysChangedAt = changed }), 0, 100)
            .Should().Be(FeedApplyResult.Updated);
        var before = Flags();
        h.Vm.RefreshRecipientPays();
        confirmation.SetResult(true);
        await pending;

        Flags().Should().Equal(before);
        h.Customers.GetById(instagram.Id)!.RecipientPaysActive.Should().BeTrue();
        h.Customers.GetById(tiktok.Id)!.RecipientPaysActive.Should().BeTrue();
        h.Vm.RecipientPaysMessage.Should().Contain("yeniden onaylayın");
        h.Vm.ClearRecipientPaysCommand.CanExecute(null).Should().BeTrue();

        await h.Vm.ClearRecipientPaysCommand.ExecuteAsync(null);
        drawers.Verify(d => d.ShowAsync("Alıcı ödemeli işaretini kaldır", It.IsAny<Func<Drawer, object>>()), Times.Exactly(2));
        h.Customers.GetPaymentPerson(instagram.Id).RecipientPaysActive.Should().BeFalse();
        h.Vm.RecipientPaysMessage.Should().BeNull();

        (string, bool, long?, long)[] Flags() => sync.GetForPush(0, 10)
            .Select(row => (row.Id, row.Fields.RecipientPaysActive, row.Fields.RecipientPaysChangedAt, row.SyncSeq))
            .ToArray();
    }

    [Fact]
    public async Task Alici_odemeli_onayi_acikken_uyeler_degistiyse_kart_tazelenir_yeniden_onay_ister()
    {
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        drawers.SetupSequence(d => d.ShowAsync("Alıcı ödemeli işaretini kaldır", It.IsAny<Func<Drawer, object>>()))
            .Returns(confirmation.Task)
            .ReturnsAsync(true);
        var h = Build(drawers: drawers.Object);
        using var db = h.Db;
        var instagram = SeedCustomer(h, id: Guid.NewGuid().ToString("N"), username: Guid.NewGuid().ToString("N"),
            displayName: null);
        var tiktok = SeedCustomer(h, id: Guid.NewGuid().ToString("N"), username: Guid.NewGuid().ToString("N"),
            platform: "tiktok", displayName: null);
        var group = Guid.NewGuid().ToString("N");
        foreach (var id in new[] { instagram.Id, tiktok.Id })
        {
            h.Customers.SetGroupId(id, group);
            h.Customers.SetRecipientPaysActive(id, true);
        }

        h.Vm.Load(instagram.Id).Should().BeTrue();
        var unsavedNotes = Guid.NewGuid().ToString("N");
        h.Vm.NotesEdit = unsavedNotes;
        var pending = h.Vm.ClearRecipientPaysCommand.ExecuteAsync(null);
        h.Vm.ClearRecipientPaysCommand.CanExecute(null).Should().BeFalse();
        h.Customers.UnmergeGroup(group);
        confirmation.SetResult(true);
        await pending;

        h.Customers.GetById(instagram.Id)!.RecipientPaysActive.Should().BeTrue();
        h.Customers.GetById(tiktok.Id)!.RecipientPaysActive.Should().BeTrue();
        h.Vm.RecipientPaysMessage.Should().Contain("yeniden onaylayın");
        h.Vm.Identities.Should().Equal($"Instagram: {instagram.Username}");

        await h.Vm.ClearRecipientPaysCommand.ExecuteAsync(null);

        drawers.Verify(d => d.ShowAsync("Alıcı ödemeli işaretini kaldır", It.IsAny<Func<Drawer, object>>()), Times.Exactly(2));
        h.Customers.GetById(instagram.Id)!.RecipientPaysActive.Should().BeFalse();
        h.Customers.GetById(tiktok.Id)!.RecipientPaysActive.Should().BeTrue();
        h.Vm.RecipientPaysActive.Should().BeFalse();
        h.Vm.RecipientPaysMessage.Should().BeNull();
        h.Vm.ClearRecipientPaysCommand.CanExecute(null).Should().BeFalse();
        h.Vm.NotesEdit.Should().Be(unsavedNotes);
        h.Customers.GetById(instagram.Id)!.Notes.Should().BeNull();
    }

    // ─── Kimlik rozetleri ────────────────────────────────────────────────────

    [Fact]
    public void Identity_badge_shows_the_platform_username_not_the_persons_name()
    {
        // Kayıt formundan gelen müşteride DisplayName = Ad Soyad (arama listesi
        // için). Rozet bunu gösterirse operatör Instagram kullanıcı adını hiç
        // göremez — "Instagram: Örnek Müşteri" gibi.
        var h = Build();
        SeedCustomer(h, id: "c1", platform: "instagram",
                     username: "ornek.tasarim", displayName: "Örnek Müşteri");

        h.Vm.Load("c1").Should().BeTrue();

        h.Vm.Identities.Should().ContainSingle()
            .Which.Should().Be("Instagram: ornek.tasarim");
    }

    [Fact]
    public void YouTube_identity_badge_shows_the_handle_because_username_is_a_channel_id()
    {
        var h = Build();
        var channelId = YouTubeChannelId();
        SeedCustomer(h, id: "c1", platform: "youtube",
                     username: channelId, displayName: "@ornekmusteri");

        h.Vm.Load("c1").Should().BeTrue();

        h.Vm.Identities.Should().ContainSingle()
            .Which.Should().Be("YouTube: @ornekmusteri");
        h.Vm.HeaderName.Should().Be("@ornekmusteri");
        h.Vm.HeaderName.Should().NotContain(channelId);
    }

    /// <summary>Kalıba uyan kanal kimliği: "UC" + 22 karakter (son dördü verilebilir).</summary>
    private static string YouTubeChannelId(string tail = "a1B2") => "UC" + new string('x', 22 - tail.Length) + tail;

    [Fact]
    public void YouTube_row_without_a_channel_id_keeps_its_badge_as_it_was()
    {
        // Formdan açılan YouTube satırı (kullanıcı adı kanal kimliği değil): kural yalnız kanal kimlikli
        // satırın görünümünü değiştirir, bu satırın rozeti bu işten önceki gibi gösterilen adı taşır.
        var h = Build();
        SeedCustomer(h, id: "c1", platform: "youtube",
                     username: "ornekkanal", displayName: "Örnek Müşteri");

        h.Vm.Load("c1").Should().BeTrue();

        h.Vm.Identities.Should().ContainSingle()
            .Which.Should().Be("YouTube: Örnek Müşteri");
    }

    [Fact]
    public void YouTube_channel_id_without_a_handle_shows_the_full_name_then_a_placeholder_never_the_id()
    {
        var h = Build();
        var named = YouTubeChannelId("Zq_7");
        var bare = YouTubeChannelId("k9Lm");
        h.Customers.Insert(SeedTemplate("c1", named) with { FullName = "Örnek Müşteri" });
        h.Customers.Insert(SeedTemplate("c2", bare));

        h.Vm.Load("c1").Should().BeTrue();
        h.Vm.Identities.Should().ContainSingle().Which.Should().Be("YouTube: Örnek Müşteri");
        h.Vm.Display.Should().Be("Örnek Müşteri");
        h.Vm.HeaderName.Should().Be("Örnek Müşteri");

        h.Vm.Load("c2").Should().BeTrue();
        h.Vm.Identities.Should().ContainSingle().Which.Should().Be("YouTube: YouTube …k9Lm");
        h.Vm.Display.Should().Be("YouTube …k9Lm");
        h.Vm.HeaderName.Should().Be("YouTube …k9Lm");
        h.Vm.HeaderName.Should().NotContain(bare);

        static Customer SeedTemplate(string id, string channelId) =>
            new(id, "youtube", channelId, DisplayName: "", null, 100, 200, false, null, null, 0, 0m, null, null, null);
    }

    [Fact]
    public void Retired_local_name_is_shown_as_the_original_name_never_the_channel_id()
    {
        // Göç 055, bütün dal düzeltmesi madde 30 (W7D inceleme K2): bekleyen yönlendirmeli kopyanın yerel adı "<ad>#<Id>" olur; bu
        // ad yalnız yerel bir işarettir. Kartın rozeti ve başlığı özgün adı basar: kanal kimlikli satırda Ad Soyad, öbüründe ad.
        var h = Build();
        var channelId = YouTubeChannelId("Zq_7");
        h.Customers.Insert(new Customer("c1", "youtube", CustomerIdentity.RetiredUsernameOf(channelId, "c1"), DisplayName: "",
            null, 100, 200, false, null, null, 0, 0m, null, null, null) with { FullName = "Örnek Müşteri" });
        SeedCustomer(h, id: "c2", username: CustomerIdentity.RetiredUsernameOf("ornek.tasarim", "c2"), displayName: null);

        h.Vm.Load("c1").Should().BeTrue();
        h.Vm.Identities.Should().ContainSingle().Which.Should().Be("YouTube: Örnek Müşteri");
        h.Vm.Display.Should().Be("Örnek Müşteri");

        h.Vm.Load("c2").Should().BeTrue();
        h.Vm.Identities.Should().ContainSingle().Which.Should().Be("Instagram: ornek.tasarim");
        h.Vm.Display.Should().Be("ornek.tasarim");
        h.Vm.HeaderName.Should().Be("ornek.tasarim");
    }

    // ─── Section title (active session vs lifetime) ──────────────────────────

    [Fact]
    public void Load_with_active_session_scopes_labels_and_sets_session_title()
    {
        var h = Build();
        SeedCustomer(h);
        SeedActiveSession(h, "s-active");
        var s2 = new StreamSession("s-old", "Old", 10, 20, Array.Empty<string>(), null);
        h.Sessions.Insert(s2);

        SeedLabel(h, "l-active", "c1", "s-active");
        SeedLabel(h, "l-old",    "c1", "s-old");

        h.Vm.Load("c1").Should().BeTrue();

        h.Vm.LabelsSectionTitle.Should().Be("Bu yayındaki etiketler");
        h.Vm.Labels.Should().ContainSingle()
            .Which.Id.Should().Be("l-active",
                "the active-session view must hide labels from prior sessions");
    }

    [Fact]
    public void Load_with_no_active_session_uses_lifetime_view_and_sets_lifetime_title()
    {
        var h = Build();
        SeedCustomer(h);
        // Session ended → no active session.
        var s = new StreamSession("s-old", "Old", 10, 20, Array.Empty<string>(), null);
        h.Sessions.Insert(s);
        SeedLabel(h, "l-old", "c1", "s-old");

        h.Vm.Load("c1").Should().BeTrue();

        h.Vm.LabelsSectionTitle.Should().Be("Tüm etiketler");
        h.Vm.Labels.Should().ContainSingle().Which.Id.Should().Be("l-old");
    }

    // ─── Giveaway participation history ──────────────────────────────────────

    [Fact]
    public void Load_includes_giveaway_participations()
    {
        var h = Build();
        SeedCustomer(h);
        SeedActiveSession(h, "s-active");

        var giveaway = new Giveaway(
            "g1", "s-active", "kazan", 60, 1, null, true, "seed",
            StartedAt: 110, EndedAt: 200, CancelledAt: null, AnimationId: "wheel");
        h.Giveaways.Insert(giveaway);
        h.Giveaways.AddParticipant(new GiveawayParticipant(
            "p1", "g1", "c1", "instagram", "alice", 120, IsWinner: true));

        h.Vm.Load("c1").Should().BeTrue();

        h.Vm.Giveaways.Should().ContainSingle()
            .Which.IsWinner.Should().BeTrue();
        h.Vm.Giveaways[0].GiveawayId.Should().Be("g1");
        h.Vm.Giveaways[0].Keyword.Should().Be("kazan");
    }

    [Fact]
    public void Reloading_a_different_customer_replaces_label_and_giveaway_collections()
    {
        var h = Build();
        SeedCustomer(h, id: "c1", username: "alice");
        SeedCustomer(h, id: "c2", username: "bob");
        SeedActiveSession(h, "s-active");
        SeedLabel(h, "l-alice", "c1", "s-active");
        SeedLabel(h, "l-bob",   "c2", "s-active");

        h.Vm.Load("c1").Should().BeTrue();
        h.Vm.Labels.Should().ContainSingle().Which.Id.Should().Be("l-alice");

        h.Vm.Load("c2").Should().BeTrue();
        h.Vm.Labels.Should().ContainSingle().Which.Id.Should().Be("l-bob");
        h.Vm.Username.Should().Be("bob");
    }

    // ─── SaveNotes ───────────────────────────────────────────────────────────

    [Fact]
    public void SaveNotes_persists_NotesEdit_to_the_repository()
    {
        var h = Build();
        SeedCustomer(h, notes: "old");

        h.Vm.Load("c1").Should().BeTrue();
        h.Vm.NotesEdit = "yeni not";
        h.Vm.SaveNotesCommand.Execute(null);

        h.Customers.GetById("c1")!.Notes.Should().Be("yeni not");
    }

    [Fact]
    public void SaveNotes_with_whitespace_only_input_normalizes_to_null()
    {
        // Repo normalization is a property of CustomerRepository.UpdateNotes;
        // we assert end-to-end here so future VM-level trimming changes don't
        // silently drift away from the backend contract.
        var h = Build();
        SeedCustomer(h, notes: "old");

        h.Vm.Load("c1").Should().BeTrue();
        h.Vm.NotesEdit = "   ";
        h.Vm.SaveNotesCommand.Execute(null);

        h.Customers.GetById("c1")!.Notes.Should().BeNull();
    }

    [Fact]
    public void SaveNotes_before_Load_is_a_noop()
    {
        var h = Build();
        SeedCustomer(h, notes: "untouched");

        // No Load() call yet → _customerId is null.
        h.Vm.NotesEdit = "should not persist";
        h.Vm.SaveNotesCommand.Execute(null);

        h.Customers.GetById("c1")!.Notes.Should().Be("untouched");
    }

    // ─── U12: pencere açıkken yerel taşıma ───────────────────────────────────

    [Fact]
    public void SaveNotes_pencere_acikken_musteri_tasinsa_da_not_asil_kayda_yazilir()
    {
        var h = Build();
        SeedCustomer(h, id: "c1", username: "alice");
        SeedCustomer(h, id: "k1", username: "Alice");
        h.Vm.Load("c1").Should().BeTrue();

        // Pencere açıkken push yanıtı c1'i asıl kayda taşıdı (U12).
        new CustomerSyncRepository(h.Db).RekeyToLocal("c1", "k1", pushedThroughSeq: long.MaxValue, nowUnix: 1_791_000_000)
            .Should().Be(RekeyResult.Rekeyed);
        h.Vm.NotesEdit = "kapıya bırak";
        h.Vm.SaveNotesCommand.Execute(null);

        h.Customers.GetById("k1")!.Notes.Should().Be("kapıya bırak", "0 satır güncellenip not sessizce kaybolmasın");
    }

    [Fact]
    public void Load_tasinmis_Idyi_asil_kayitla_acar()
    {
        var h = Build();
        SeedActiveSession(h, "s-active");
        SeedCustomer(h, id: "c1", username: "alice");
        SeedCustomer(h, id: "k1", username: "Alice", notes: "asıl");
        SeedLabel(h, "l-k1", "k1", "s-active");
        new CustomerSyncRepository(h.Db).RekeyToLocal("c1", "k1", pushedThroughSeq: long.MaxValue, nowUnix: 1_791_000_000)
            .Should().Be(RekeyResult.Rekeyed);

        h.Vm.Load("c1").Should().BeTrue("arama listesindeki eski kart da açılır");
        h.Vm.NotesEdit.Should().Be("asıl");
        h.Vm.Labels.Should().ContainSingle("etiket ve çekiliş okumaları da güncel Id'yle")
            .Which.Id.Should().Be("l-k1");
    }

    [Fact]
    public void Etiket_listesi_pencere_acikken_tasinan_musteride_bos_kalmaz()
    {
        var h = Build();
        SeedActiveSession(h, "s-active");
        SeedCustomer(h, id: "c1", username: "alice");
        SeedCustomer(h, id: "k1", username: "Alice");
        SeedLabel(h, "l-1", "c1", "s-active", cancelledAt: 150, cancelReason: "wrong-price");
        h.Vm.Load("c1").Should().BeTrue();
        h.Vm.SelectedLabels.Add(h.Vm.Labels.Single());

        // Pencere açıkken c1 asıl kayda taşındı; etiketi de k1'e geçti.
        new CustomerSyncRepository(h.Db).RekeyToLocal("c1", "k1", pushedThroughSeq: long.MaxValue, nowUnix: 1_791_000_000)
            .Should().Be(RekeyResult.Rekeyed);
        h.Vm.UncancelSelectedCommand.Execute(null);   // listeyi yeniden okur

        h.Vm.Labels.Should().ContainSingle("liste eski Id'yle boş okunmasın")
            .Which.Id.Should().Be("l-1");
        h.Vm.Labels.Single().IsCancelled.Should().BeFalse();
    }

    [Fact]
    public void Load_tasimadan_kalan_iki_acik_kargoyu_uyarir()
    {
        // Taşıma kargoları birleştirmez: kopyanın ve asıl kaydın açık dosyaları aynı kişide kalır.
        var h = Build(withShipments: true);
        SeedCustomer(h, id: "c1", username: "alice");
        SeedCustomer(h, id: "k1", username: "Alice");
        var shipments = new ShipmentRepository(h.Db);
        SeedActiveSession(h);
        shipments.Insert(new Shipment("kargo-1", "c1", ShipmentStatus.Pending, 100, null, null, 0m));
        h.Labels.Insert(new Label("l-1", "s-active", "c1", "instagram", "alice", "aldım", null, 100m, 110, null)
            with { ShipmentId = "kargo-1" });

        h.Vm.Load("c1").Should().BeTrue();
        h.Vm.OpenShipmentWarning.Should().BeNull("tek açık dosya olağan durum");

        shipments.Insert(new Shipment("kargo-2", "k1", ShipmentStatus.Held, 120, 130, null, 0m));
        h.Labels.Insert(new Label("l-2", "s-active", "k1", "instagram", "Alice", "aldım", null, 100m, 120, null)
            with { ShipmentId = "kargo-2" });
        new CustomerSyncRepository(h.Db).RekeyToLocal("c1", "k1", pushedThroughSeq: long.MaxValue, nowUnix: 1_791_000_000)
            .Should().Be(RekeyResult.Rekeyed);

        h.Vm.Load("c1").Should().BeTrue();
        // Spec 2026-12-21 §6: uyarı hesap dökümüyle; taşınan etiket asıl kaydın hesabında sayılır.
        h.Vm.OpenShipmentWarning.Should().Be(
            "Bu kişinin 2 açık kargo dosyası var (Instagram @Alice: 2 etiket). "
            + "Bir sonraki kargo kararı hepsine birden uygulanır.");
    }

    // ─── CanCancelSelected / CanUncancelSelected ─────────────────────────────

    [Fact]
    public void Cancel_and_Uncancel_can_execute_default_to_false_with_no_selection()
    {
        var h = Build();
        SeedCustomer(h);

        h.Vm.Load("c1").Should().BeTrue();

        h.Vm.CancelSelectedCommand.CanExecute(null).Should().BeFalse();
        h.Vm.UncancelSelectedCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void Selecting_an_active_label_enables_Cancel_only()
    {
        var h = Build();
        SeedCustomer(h);
        SeedActiveSession(h, "s-active");
        SeedLabel(h, "l-active", "c1", "s-active");
        h.Vm.Load("c1").Should().BeTrue();

        h.Vm.SelectedLabels.Add(h.Vm.Labels.Single());

        h.Vm.CancelSelectedCommand.CanExecute(null).Should().BeTrue();
        h.Vm.UncancelSelectedCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void Selecting_a_cancelled_label_enables_Uncancel_only()
    {
        var h = Build();
        SeedCustomer(h);
        SeedActiveSession(h, "s-active");
        SeedLabel(h, "l-cancelled", "c1", "s-active",
                  cancelledAt: 150, cancelReason: "wrong-price");
        h.Vm.Load("c1").Should().BeTrue();

        h.Vm.Labels.Single().IsCancelled.Should().BeTrue();
        h.Vm.SelectedLabels.Add(h.Vm.Labels.Single());

        h.Vm.CancelSelectedCommand.CanExecute(null).Should().BeFalse();
        h.Vm.UncancelSelectedCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void Mixed_selection_enables_both_commands()
    {
        // Two rows: one active, one cancelled. The cancel button targets the
        // active subset; the uncancel button targets the cancelled subset.
        // Both should report CanExecute=true so the operator can pick.
        var h = Build();
        SeedCustomer(h);
        SeedActiveSession(h, "s-active");
        SeedLabel(h, "l-active",    "c1", "s-active");
        SeedLabel(h, "l-cancelled", "c1", "s-active",
                  cancelledAt: 150, cancelReason: "wrong-price");
        h.Vm.Load("c1").Should().BeTrue();

        foreach (var row in h.Vm.Labels) h.Vm.SelectedLabels.Add(row);

        h.Vm.CancelSelectedCommand.CanExecute(null).Should().BeTrue();
        h.Vm.UncancelSelectedCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void Clearing_selection_drops_both_predicates_back_to_false()
    {
        var h = Build();
        SeedCustomer(h);
        SeedActiveSession(h, "s-active");
        SeedLabel(h, "l-active", "c1", "s-active");
        h.Vm.Load("c1").Should().BeTrue();

        h.Vm.SelectedLabels.Add(h.Vm.Labels.Single());
        h.Vm.CancelSelectedCommand.CanExecute(null).Should().BeTrue();

        h.Vm.SelectedLabels.Clear();
        h.Vm.CancelSelectedCommand.CanExecute(null).Should().BeFalse();
        h.Vm.UncancelSelectedCommand.CanExecute(null).Should().BeFalse();
    }

    [Theory]
    [InlineData("bank-overpayment", "Havale fazlası")]
    [InlineData("refund-full", "Hatalı ürün iadesi")]
    [InlineData("yeni-tur", "yeni-tur")]   // tanınmayan tür ham adıyla
    public void Bakiye_hareketinin_turu_turkce_etiketle_gosterilir(string kind, string expected)
    {
        var row = BalanceTransactionRow.FromDto(new CustomerBalanceTransactionDto(
            Guid.NewGuid(), 25m, kind, null, null, null, null, DateTimeOffset.UtcNow));

        row.KindLabel.Should().Be(expected);
    }

    // ─── "Ürün ekle" (yayın dışı satış; plan 2026-12-18 W06) ─────────────────

    [Fact]
    public async Task UrunEkle_ModOffGizli()
    {
        using var bed = new OrderDeck.Tests.Sync.SalesEditTestBed();
        var customer = bed.SaleCustomer().ToString("N");
        var drawers = new Mock<IDrawerService>(MockBehavior.Strict);
        var balanceApi = new LicenseApiClient(
            new HttpClient(new StubHandler()) { BaseAddress = new Uri("https://stub") }, new LicenseTokenStore());
        var clock = new Mock<IClock>();
        clock.Setup(c => c.UnixNow()).Returns(2_000L);

        CustomerDetailViewModel Card(bool routed = true)
        {
            var vm = new CustomerDetailViewModel(bed.Customers, bed.LabelRepo, bed.Labels,
                new GiveawayRepository(bed.Db), new StreamSessionService(bed.Sessions, clock.Object), balanceApi,
                drawers.Object, editor: routed ? bed.Router : null, catalog: new CatalogReplicaRepository(bed.Db));
            vm.Load(customer).Should().BeTrue();
            return vm;
        }

        // Mod Off: satışın yazıcısı sunucu değil, düğme hiç görünmez (yerel düzenleyici de böyle).
        bed.ModeOff();
        bed.Server.OffBroadcastReady = true;
        var off = Card();
        off.IsAddOffBroadcastSaleVisible.Should().BeFalse();
        off.AddOffBroadcastSaleCommand.CanExecute(null).Should().BeFalse();
        await off.AddOffBroadcastSaleCommand.ExecuteAsync(null);
        Card(routed: false).IsAddOffBroadcastSaleVisible.Should().BeFalse();

        // Mod On, sunucu henüz açmadı: görünür, pasif, sebep araç ipucunda.
        bed.ModeOn();
        bed.Server.OffBroadcastReady = false;
        var notReady = Card();
        notReady.IsAddOffBroadcastSaleVisible.Should().BeTrue();
        notReady.AddOffBroadcastSaleCommand.CanExecute(null).Should().BeFalse();
        notReady.AddOffBroadcastSaleBlockedReason.Should()
            .Be("Yayın dışı satış henüz açılmadı; bütün bilgisayarların güncellenmesi bekleniyor.");
        await notReady.AddOffBroadcastSaleCommand.ExecuteAsync(null);

        // Çevrimdışı: pasif, sebebiyle.
        bed.Server.OffBroadcastReady = true;
        bed.Online = false;
        var offline = Card();
        offline.IsAddOffBroadcastSaleVisible.Should().BeTrue();
        offline.AddOffBroadcastSaleCommand.CanExecute(null).Should().BeFalse();
        offline.AddOffBroadcastSaleBlockedReason.Should().Be("Bu değişiklik için sunucu bağlantısı gerekli");

        // Hazır: etkin.
        bed.Online = true;
        var ready = Card();
        ready.IsAddOffBroadcastSaleVisible.Should().BeTrue();
        ready.AddOffBroadcastSaleBlockedReason.Should().BeNull();
        ready.AddOffBroadcastSaleCommand.CanExecute(null).Should().BeTrue();

        drawers.Verify(d => d.ShowAsync(It.IsAny<string>(), It.IsAny<Func<Drawer, object>>()), Times.Never);
        bed.Server.CommandCalls.Should().BeEmpty();
        bed.HttpCount.Should().Be(0);
    }

    /// <summary>
    /// m2 incelemesi: kart açıkken sunucu yayın dışı satışı açar ya da bağlantı gidip gelir. "Ürün ekle" her satış turunun
    /// bitişinde (<c>SalesChangesPullService.TourCompleted</c>) yeniden okunur; tur arka planda biter, okuma kartın açıldığı
    /// bağlamda (arayüz) yapılır. Kart kapanınca (<c>StopSalesStateWatch</c>) abonelik bırakılır.
    /// </summary>
    [Fact]
    public void UrunEkle_KartAcikken_TurBitinceYenidenOkunur()
    {
        using var bed = new OrderDeck.Tests.Sync.SalesEditTestBed();
        var customer = bed.SaleCustomer().ToString("N");
        bed.ModeOn();
        bed.Server.OffBroadcastReady = false;
        var pull = bed.CreatePull();
        var balanceApi = new LicenseApiClient(
            new HttpClient(new StubHandler()) { BaseAddress = new Uri("https://stub") }, new LicenseTokenStore());
        var clock = new Mock<IClock>();
        clock.Setup(c => c.UnixNow()).Returns(2_000L);
        void Tour() => Task.Run(() => pull.TourOnceAsync(System.Threading.CancellationToken.None)).GetAwaiter().GetResult();

        var previous = System.Threading.SynchronizationContext.Current;
        var ui = new PumpedContext();
        System.Threading.SynchronizationContext.SetSynchronizationContext(ui);
        try
        {
            var card = new CustomerDetailViewModel(bed.Customers, bed.LabelRepo, bed.Labels,
                new GiveawayRepository(bed.Db), new StreamSessionService(bed.Sessions, clock.Object), balanceApi,
                new Mock<IDrawerService>(MockBehavior.Strict).Object, editor: bed.Router,
                catalog: new CatalogReplicaRepository(bed.Db), salesPull: pull);
            card.Load(customer).Should().BeTrue();
            card.AddOffBroadcastSaleCommand.CanExecute(null).Should().BeFalse("ön koşul: sunucu henüz açmadı");
            card.StartSalesStateWatch();

            bed.Server.OffBroadcastReady = true;
            Tour();
            card.AddOffBroadcastSaleCommand.CanExecute(null).Should().BeFalse("tur arka planda biter, okuma arayüz bağlamında");
            ui.Pump();
            card.AddOffBroadcastSaleCommand.CanExecute(null).Should().BeTrue("kart açıkken sunucu yayın dışı satışı açtı");
            card.AddOffBroadcastSaleBlockedReason.Should().BeNull();

            bed.Online = false;
            Tour();
            ui.Pump();
            card.AddOffBroadcastSaleBlockedReason.Should().Be("Bu değişiklik için sunucu bağlantısı gerekli");
            card.AddOffBroadcastSaleCommand.CanExecute(null).Should().BeFalse();

            bed.Online = true;
            Tour();
            ui.Pump();
            card.AddOffBroadcastSaleCommand.CanExecute(null).Should().BeTrue("bağlantı geri geldi");

            card.StopSalesStateWatch();
            bed.Online = false;
            Tour();
            ui.Pump();
            card.AddOffBroadcastSaleCommand.CanExecute(null).Should().BeTrue("kapanan kart turu dinlemez");
        }
        finally
        {
            System.Threading.SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>
    /// Yayın dışı satış yalnız karttan iptal edilir. Satır çevrimdışıyken seçildiyse "İptal" sunucu bağlantısı sebebiyle
    /// pasiftir; bağlantı geri gelince satış turunun bitişinde (<c>TourCompleted</c>) seçili satırların düğmeleri de
    /// yeniden okunur, operatör seçimi yenilemek zorunda kalmaz. Kart kapanınca (<c>StopSalesStateWatch</c>) tepki yok.
    /// </summary>
    [Fact]
    public void Iptal_KartAcikken_BaglantiDonunce_TurBitinceYenidenOkunur()
    {
        using var bed = new OrderDeck.Tests.Sync.SalesEditTestBed();
        var customerId = bed.SaleCustomer();
        var customer = customerId.ToString("N");
        bed.ModeOn();
        bed.Server.OffBroadcastReady = true;
        var day = bed.Server.SeedOffBroadcastSession(new DateOnly(2026, 12, 17));
        bed.RemoteOrder(day, customerId, 120m, printed: false);
        var pull = bed.CreatePull();
        var balanceApi = new LicenseApiClient(
            new HttpClient(new StubHandler()) { BaseAddress = new Uri("https://stub") }, new LicenseTokenStore());
        var clock = new Mock<IClock>();
        clock.Setup(c => c.UnixNow()).Returns(2_000L);
        void Tour() => Task.Run(() => pull.TourOnceAsync(System.Threading.CancellationToken.None)).GetAwaiter().GetResult();
        Tour();   // satırı akışla yerele indirir

        var previous = System.Threading.SynchronizationContext.Current;
        var ui = new PumpedContext();
        System.Threading.SynchronizationContext.SetSynchronizationContext(ui);
        try
        {
            var card = new CustomerDetailViewModel(bed.Customers, bed.LabelRepo, bed.Labels,
                new GiveawayRepository(bed.Db), new StreamSessionService(bed.Sessions, clock.Object), balanceApi,
                new Mock<IDrawerService>(MockBehavior.Strict).Object, editor: bed.Router,
                catalog: new CatalogReplicaRepository(bed.Db), salesPull: pull);
            card.Load(customer).Should().BeTrue();
            card.Labels.Should().ContainSingle("ön koşul: kartta yayın dışı satırı");
            card.StartSalesStateWatch();

            bed.Online = false;
            card.SelectedLabels.Add(card.Labels.Single());
            card.CancelBlockedReason.Should().Be("Bu değişiklik için sunucu bağlantısı gerekli");
            card.CancelSelectedCommand.CanExecute(null).Should().BeFalse("seçim çevrimdışıyken yapıldı");

            bed.Online = true;
            Tour();
            card.CancelSelectedCommand.CanExecute(null).Should().BeFalse("tur arka planda biter, okuma arayüz bağlamında");
            ui.Pump();
            card.CancelBlockedReason.Should().BeNull("bağlantı geri geldi");
            card.CancelSelectedCommand.CanExecute(null).Should().BeTrue("seçim yenilenmeden etkin");

            card.StopSalesStateWatch();
            bed.Online = false;
            Tour();
            ui.Pump();
            card.CancelBlockedReason.Should().BeNull("kapanan kart turu dinlemez");
            card.CancelSelectedCommand.CanExecute(null).Should().BeTrue();
        }
        finally
        {
            System.Threading.SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>Arayüz bağlamının yerine: gönderilen işleri test sırayla çalıştırır.</summary>
    private sealed class PumpedContext : System.Threading.SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(System.Threading.SendOrPostCallback Work, object? State)>
            _posted = new();

        public override void Post(System.Threading.SendOrPostCallback d, object? state) => _posted.Enqueue((d, state));

        public void Pump()
        {
            while (_posted.TryDequeue(out var item)) item.Work(item.State);
        }
    }

    /// <summary>Tüm balance HTTP istekleri için sessiz 404 — VM'in
    /// fire-and-forget balance fetch'i test akışını etkilemesin.</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            return System.Threading.Tasks.Task.FromResult(
                new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }
}
