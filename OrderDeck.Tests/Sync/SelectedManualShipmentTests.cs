using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.Services.Sales;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Storage;
using Xunit;

namespace OrderDeck.Tests.Sync;

public sealed class SelectedManualShipmentTests : IDisposable
{
    internal sealed class BankState : IBankStateSource
    {
        private BankStateObservation? _current;
        public Action? BeforeRead { get; set; }
        public BankStateObservation? CurrentBankState
        {
            get
            {
                BeforeRead?.Invoke();
                return _current;
            }
            set => _current = value;
        }
        public BankStateObservation? GetCurrentBankState(DbWrite write) => CurrentBankState;
        public event EventHandler? BankStateChanged;

        public void Publish(BankStateObservation? observation)
        {
            CurrentBankState = observation;
            BankStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private readonly SalesEditTestBed _bed = new();
    private readonly BankState _bankState = new();
    private readonly SalesEditRouter _router;
    private FakeSalesServer Server => _bed.Server;

    public SelectedManualShipmentTests()
    {
        _router = CreateRouter(_bed, _bankState);
        _bed.ModeOn();
        _bankState.CurrentBankState = Observe(_bed);
    }

    public void Dispose() => _bed.Dispose();

    internal static SalesEditRouter CreateRouter(SalesEditTestBed bed, IBankStateSource bankState,
        IDbConnectionFactory? stateDb = null, ShipmentService? shipments = null, ShipmentRepository? shipmentRepo = null) =>
        new(bed.Labels, bed.LabelRepo, bed.Sessions, new SalesSyncStateRepository(stateDb ?? bed.Db), bed.Gate, bed.Commands,
            bed.Sender, bed.Connectivity, shipments ?? bed.Shipments, shipmentRepo ?? bed.ShipmentRepo, bed.Customers, () => bed.LastFeedSyncAt,
            NullLogger<SalesEditRouter>.Instance, bankState, bed.Pending);

    internal static BankStateObservation Observe(SalesEditTestBed bed)
    {
        const long generation = 1;
        var auth = new AuthRecord(Guid.NewGuid(), "", "", Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.AddHours(1));
        bed.Api.GetBankAuthSnapshot = () => (auth, generation);
        bed.Api.StartBankRetry = (expected, send) => expected == generation ? send(auth) : null;
        return new BankStateObservation(bed.Server.LicenseId, auth.CustomerId, generation,
            bed.Envelope.ReplicaId!.Value, Bank: null, SupportsShipmentSubset: true, ObservedAt: DateTimeOffset.UtcNow,
            LicenseGeneration: 1);
    }

    private static string N(Guid id) => id.ToString("N");

    private static SalesCommandExpected Pick(ManualShipmentSelection selection, Guid order) =>
        selection.Candidates.Should().ContainSingle(c => c.Label.Id == N(order)).Subject.Expected!;

    private void Yenilemede(Action action)
    {
        var scope = _bankState.CurrentBankState!;
        var auth = new AuthRecord(scope.AccountId, "", "", N(Guid.NewGuid()), DateTimeOffset.UtcNow.AddHours(1));
        _bed.Api.GetBankAuthSnapshot = () => (auth, scope.AuthGeneration);
        _bed.Api.StartBankRetry = (generation, send) => generation == scope.AuthGeneration ? send(auth) : null;
        _bed.Api.OnSessionUnauthorized = (generation, rejected, _) =>
        {
            Assert.Equal(scope.AuthGeneration, generation);
            Assert.Equal(auth.Token, rejected);
            auth = auth with { Token = N(Guid.NewGuid()) };
            action();
            return Task.FromResult<string?>(auth.Token);
        };
    }

    [Theory]
    [InlineData(ShipmentDirective.RecipientPays)]
    [InlineData(ShipmentDirective.Normal)]
    public async Task Elle_gir_ilk_401de_ayni_komutla_devam_eder(ShipmentDirective directive)
    {
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        var refreshes = 0;
        Yenilemede(() => refreshes++);
        Server.EnqueueStatus(FakeSalesServer.Commands, 401);
        Server.DuringPush = endpoint =>
        {
            // İlk bağlama kabul edilirken sıradaki kargo kararının ilk denemesini reddet.
            if (endpoint == FakeSalesServer.SalesCommands && Server.CommandCalls.Count == 2)
                Server.EnqueueStatus(FakeSalesServer.Commands, 401);
        };

        var step = await _router.RunSelectedManualShipmentAsync(
            N(customer), directive, selection, [Pick(selection, order)]);

        Assert.True(step.AttachApplied);
        Assert.Null(step.Warning);
        if (directive == ShipmentDirective.Normal)
        {
            var id = _bed.LabelRepo.GetById(N(order))!.ShipmentId!;
            var decision = await _router.DecideSelectedManualShipmentAsync(
                N(customer), selection, _bed.ShipmentRepo.GetById(id)!, ShipmentDecision.ShipNow);
            Assert.Null(decision.Problem);
        }
        else Assert.True(step.DirectiveApplied);

        Assert.Equal(2, refreshes);
        var calls = Server.CommandCalls;
        Assert.Equal(4, calls.Count);
        Assert.Equal(SalesCommandKinds.AttachShipment, calls[0].Command.Kind);
        Assert.Equal(calls[0].RawJson, calls[1].RawJson);
        Assert.Equal(SalesCommandKinds.ShipmentDecision, calls[2].Command.Kind);
        Assert.Equal(calls[2].RawJson, calls[3].RawJson);
        Assert.NotEqual(calls[0].Command.CommandId, calls[2].Command.CommandId);
        Assert.Empty(_bed.Pending.List());
    }

    [Theory]
    [InlineData("seçim", SalesCommandStatus.Stale)]
    [InlineData("lisans", SalesCommandStatus.NotReady)]
    [InlineData("kopya", SalesCommandStatus.NotReady)]
    [InlineData("bayat", SalesCommandStatus.NotReady)]
    [InlineData("form", SalesCommandStatus.NotReady)]
    public async Task Yenilemede_secim_kapsam_veya_niyet_degisirse_ikinci_Post_gitmez(
        string degisen, SalesCommandStatus durum)
    {
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        var current = true;
        Yenilemede(() =>
        {
            var scope = _bankState.CurrentBankState!;
            if (degisen == "seçim")
                _bed.Exec("UPDATE Label SET ServerVersion = ServerVersion + 1 WHERE Id = @id", new { id = N(order) });
            if (degisen == "lisans") _bankState.CurrentBankState = scope with { LicenseGeneration = scope.LicenseGeneration + 1 };
            if (degisen == "kopya") _bankState.CurrentBankState = scope with { ReplicaId = Guid.NewGuid() };
            if (degisen == "bayat") _bankState.CurrentBankState = scope with { IsStale = true };
            if (degisen == "form") current = false;
        });
        Server.EnqueueStatus(FakeSalesServer.Commands, 401);

        var step = await _router.RunSelectedManualShipmentAsync(N(customer), ShipmentDirective.RecipientPays,
            selection, [Pick(selection, order)], intentIsCurrent: () => current);

        Assert.Equal(durum, step.CommandStatus);
        Assert.Single(Server.CommandCalls);
        Assert.False(step.AttachApplied);
        Assert.Null(_bed.LabelRepo.GetById(N(order))!.ShipmentId);
        Assert.Empty(_bed.Pending.List());
    }

    [Fact]
    public async Task Yonerge_yenilenirken_form_degisirse_bag_korunur_karar_tekrarlanmaz()
    {
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        var current = true;
        Yenilemede(() => current = false);
        Server.DuringPush = endpoint =>
        {
            if (endpoint == FakeSalesServer.SalesCommands)
                Server.EnqueueStatus(FakeSalesServer.Commands, 401);
        };

        var step = await _router.RunSelectedManualShipmentAsync(N(customer), ShipmentDirective.RecipientPays,
            selection, [Pick(selection, order)], intentIsCurrent: () => current);

        Assert.True(step.AttachApplied);
        Assert.False(step.DirectiveApplied);
        Assert.Equal(SalesCommandMessages.ShipmentDecisionFailed(
            "Ödeme formu veya müşteri bilgisi değişti. Kargo durumunu dosyadan kontrol edin."), step.Warning);
        Assert.Equal(new[] { SalesCommandKinds.AttachShipment, SalesCommandKinds.ShipmentDecision },
            Server.CommandCalls.Select(call => call.Command.Kind));
        Assert.NotNull(_bed.LabelRepo.GetById(N(order))!.ShipmentId);
        Assert.Empty(_bed.Pending.List());
    }

    [Fact]
    public async Task Yenileme_basarisizsa_elle_gir_oturum_uyarisi_verir()
    {
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        Server.EnqueueStatus(FakeSalesServer.Commands, 401);
        _bed.Api.OnSessionUnauthorized = (_, _, _) => Task.FromResult<string?>(null);

        var step = await _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.Normal, selection, [Pick(selection, order)]);

        Assert.Equal(SalesCommandStatus.Failed, step.CommandStatus);
        Assert.Contains("Oturum doğrulanamadı. Biraz sonra yeniden deneyin; sürerse yeniden giriş yapın.", step.Warning);
        Assert.Single(Server.CommandCalls);
        Assert.False(step.AttachApplied);
        Assert.Empty(_bed.Pending.List());
    }

    [Fact]
    public async Task Sadece_secilen_Id_ve_ekranda_gorulen_surum_gider()
    {
        var (session, customer, order) = await _bed.RemoteLabelAsync(110m);
        var other = _bed.RemoteOrder(session, customer, 40m);
        await _bed.PullAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        var selected = Pick(selection, order);
        selected.Version.Should().Be(1);
        Server.MutateOrder(other, r => r with { Price = 45m });
        var later = _bed.RemoteOrder(session, customer, 65m);
        _bankState.CurrentBankState = _bankState.CurrentBankState! with { ObservedAt = DateTimeOffset.UtcNow };

        var result = await _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.Normal, selection, [selected]);

        result.AttachApplied.Should().BeTrue();
        result.Warning.Should().BeNull();
        result.ChangedLabelIds.Should().Equal(N(order));
        var call = Server.CommandCalls.Should().ContainSingle().Subject.Command;
        call.Payload!.Value.GetProperty("subset").GetBoolean().Should().BeTrue();
        call.Expected!.Select(e => (e!.OrderId, e.Version)).Should().Equal([(order, selected.Version)]);
        var shipment = _bed.LabelRepo.GetById(N(order))!.ShipmentId;
        shipment.Should().NotBeNull();
        _bed.ShipmentRepo.GetById(shipment!)!.CumulativeAmount.Should().Be(110m);
        _bed.LabelRepo.GetById(N(other))!.ShipmentId.Should().BeNull();
        Server.Order(other)!.Row.ShipmentId.Should().BeNull();
        Server.Order(later)!.Row.ShipmentId.Should().BeNull();
        _bed.Pending.List().Should().BeEmpty();
    }

    [Fact]
    public async Task Bayat_alt_kume_yalniz_bir_Post_yapar()
    {
        var (session, customer, order) = await _bed.RemoteLabelAsync();
        var other = _bed.RemoteOrder(session, customer);
        await _bed.PullAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        var selected = Pick(selection, order);
        Server.MutateOrder(order, r => r with { Price = 123m });

        var stale = await _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.Normal, selection, [selected]);

        stale.CommandStatus.Should().Be(SalesCommandStatus.Stale);
        stale.AttachApplied.Should().BeFalse();
        Server.CommandCalls.Should().ContainSingle().Which.Command.Expected!.Single()!.Version.Should().Be(selected.Version);
        _bed.LabelRepo.GetById(N(order))!.Price.Should().Be(123m);
        _bed.Pending.List().Should().BeEmpty();

        var fresh = _router.GetManualShipmentCandidates(N(customer));
        var applied = await _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.Normal, fresh, [Pick(fresh, other)]);

        applied.AttachApplied.Should().BeTrue();
        Server.CommandCalls.Should().HaveCount(2);
        var commandIds = Server.CommandCalls.Select(call => call.Command.CommandId).ToArray();
        commandIds.Should().OnlyContain(id => id.HasValue);
        commandIds.Should().OnlyHaveUniqueItems();
        Server.CommandCalls[1].Command.Expected!.Single()!.OrderId.Should().Be(other);
        Server.Order(order)!.Row.ShipmentId.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bos_secim_komut_yazmaz(bool hasCandidates)
    {
        var customer = hasCandidates ? (await _bed.RemoteLabelAsync()).Customer : Guid.NewGuid();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        var before = _bed.HttpCount;

        var result = await _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.Normal, selection, []);

        result.AttachApplied.Should().BeFalse();
        _bed.HttpCount.Should().Be(before);
        _bed.Pending.List().Should().BeEmpty();
    }

    [Fact]
    public async Task Destek_dogrulanmadan_aday_secimi_acilmaz()
    {
        var (_, customer, _) = await _bed.RemoteLabelAsync();
        _bankState.CurrentBankState = _bankState.CurrentBankState! with { SupportsShipmentSubset = false };

        var selection = _router.GetManualShipmentCandidates(N(customer));

        selection.IsModeOn.Should().BeTrue();
        selection.Warning.Should().NotBeNullOrWhiteSpace();
        selection.Candidates.Should().BeEmpty();
        Server.CommandCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task BS1_Bayat_gozlem_yazimi_engeller_secimi_tuketmez()
    {
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        var scope = _bankState.CurrentBankState!;
        _bankState.CurrentBankState = scope with { IsStale = true };
        Task<SalesShipmentStepResult> Attach() => _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.Normal, selection, [Pick(selection, order)]);

        Assert.True(_router.IsManualShipmentSelectionCurrent(N(customer), selection));
        var blocked = await Attach();
        Assert.Equal(SalesCommandStatus.NotReady, blocked.CommandStatus);
        Assert.Contains("Bağlantı doğrulanıyor", blocked.Warning);
        Assert.Empty(Server.CommandCalls);
        Assert.Empty(_bed.Pending.List());

        _bankState.CurrentBankState = scope with { ObservedAt = scope.ObservedAt.AddSeconds(30) };
        Assert.True((await Attach()).AttachApplied);
        Assert.Single(Server.CommandCalls);
    }

    [Theory]
    [InlineData("heartbeat")]
    [InlineData("account")]
    [InlineData("authentication")]
    [InlineData("license")]
    [InlineData("license-selection")]
    [InlineData("replica")]
    [InlineData("mode")]
    [InlineData("mode-generation")]
    [InlineData("customer")]
    [InlineData("connectivity")]
    public async Task Secimden_sonra_kapsam_degismesi_yazimi_durdurur(string change)
    {
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        var scope = _bankState.CurrentBankState!;
        _bankState.CurrentBankState = change switch
        {
            "heartbeat" => null,
            "account" => scope with { AccountId = Guid.NewGuid() },
            "authentication" => scope with { AuthGeneration = scope.AuthGeneration + 1 },
            "license" => scope with { LicenseId = Guid.NewGuid() },
            "license-selection" => scope with { LicenseGeneration = scope.LicenseGeneration + 1 },
            "replica" => scope with { ReplicaId = Guid.NewGuid() },
            _ => scope,
        };
        if (change == "mode") _bed.ModeOff();
        if (change == "mode-generation") _bed.Exec("UPDATE SalesSyncState SET ModeSeenAt = 174 WHERE Id = 1");
        if (change == "connectivity") _bed.Online = false;
        if (change == "customer")
            _bed.Exec("INSERT INTO CustomerRedirect (FromId, ToId, At) VALUES (@from, @to, 1)",
                new { from = N(customer), to = N(Guid.NewGuid()) });

        var result = await _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.RecipientPays, selection, [Pick(selection, order)]);

        result.AttachApplied.Should().BeFalse();
        result.Warning.Should().NotBeNullOrWhiteSpace();
        Server.CommandCalls.Should().BeEmpty();
        _bed.LabelRepo.GetById(N(order))!.ShipmentId.Should().BeNull();
        _bed.Pending.List().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Yerel_fiyat_veya_iptal_degistiğinde_Post_gitmez(bool cancelled)
    {
        var session = _bed.LocalSession(ended: false);
        var customer = N(Guid.NewGuid());
        var id = _bed.LocalLabel(session, customer);
        _bed.Exec("UPDATE Label SET ServerVersion = 1 WHERE Id = @id", new { id });
        var selection = _router.GetManualShipmentCandidates(customer);
        var selected = Pick(selection, Guid.Parse(id));
        if (cancelled)
            _bed.Exec("UPDATE Label SET CancelledAt = 800 WHERE Id = @id", new { id });
        else
            _bed.LabelRepo.UpdatePrice(id, 215m);

        var result = await _router.RunSelectedManualShipmentAsync(
            customer, ShipmentDirective.Normal, selection, [selected]);

        result.CommandStatus.Should().Be(SalesCommandStatus.Stale);
        Server.CommandCalls.Should().BeEmpty();
        result.AttachApplied.Should().BeFalse();
        _bed.Pending.List().Should().BeEmpty();
    }

    [Fact]
    public async Task Ayni_secim_ilk_POST_beklerken_ikinci_kez_gonderilemez()
    {
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        var expected = new[] { Pick(selection, order) };
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        Server.DuringPush = endpoint =>
        {
            if (endpoint == FakeSalesServer.SalesCommands && arrived.TrySetResult()
                && !release.Wait(TimeSpan.FromSeconds(20)))
                throw new TimeoutException("İlk bağlama isteği serbest bırakılmadı.");
        };

        var first = _router.RunSelectedManualShipmentAsync(N(customer), ShipmentDirective.Normal, selection, expected);
        SalesShipmentStepResult applied;
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = await _router.RunSelectedManualShipmentAsync(N(customer), ShipmentDirective.Normal, selection, expected)
                .WaitAsync(TimeSpan.FromSeconds(5));
            second.AttachApplied.Should().BeFalse();
            second.Warning.Should().Be("Bu seçim zaten gönderildi. Siparişleri yeniden seçin.");
            first.IsCompleted.Should().BeFalse();
            Server.Order(order)!.Row.ShipmentId.Should().BeNull();
            Server.CommandCalls.Should().ContainSingle();
        }
        finally
        {
            release.Set();
            applied = await first;
        }

        applied.AttachApplied.Should().BeTrue();
        Server.Order(order)!.Row.ShipmentId.Should().NotBeNull();
        Server.CommandCalls.Should().ContainSingle();
    }

    [Fact]
    public async Task Form_niyeti_onaydan_sonra_gecersizse_Post_gitmez()
    {
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));

        var result = await _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.RecipientPays, selection, [Pick(selection, order)],
            intentIsCurrent: () => false);

        result.CommandStatus.Should().Be(SalesCommandStatus.NotReady);
        result.Warning.Should().Contain(SalesCommandMessages.ManualShipmentIntentChanged);
        result.AttachApplied.Should().BeFalse();
        Server.CommandCalls.Should().BeEmpty();
        _bed.Pending.List().Should().BeEmpty();
    }

    [Fact]
    public async Task Bekleyen_kuyruk_iptali_siparisi_secime_kapatir()
    {
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        var id = N(order);
        _bed.Sender.Enqueue(_bed.Commands.Cancel([id], Guid.NewGuid().ToString("N")), [id]);

        var result = await _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.Normal, selection, [Pick(selection, order)]);

        result.CommandStatus.Should().Be(SalesCommandStatus.Stale);
        Server.CommandCalls.Should().BeEmpty();
        _router.GetManualShipmentCandidates(N(customer)).Candidates.Should().ContainSingle()
            .Which.Expected.Should().BeNull();
        _bed.Pending.List().Should().ContainSingle();
    }

    [Fact]
    public async Task Baglama_sonrasi_mod_degismisse_esik_karari_yerel_yola_dusmez()
    {
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        var attached = await _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.Normal, selection, [Pick(selection, order)]);
        attached.AttachApplied.Should().BeTrue();
        _router.IsManualShipmentSelectionCurrent(N(customer), selection).Should().BeTrue();
        var shipment = _bed.LabelRepo.GetById(N(order))!.ShipmentId!;
        _bed.ModeOff();

        _router.IsManualShipmentSelectionCurrent(N(customer), selection).Should().BeFalse();
        var decision = await _router.DecideSelectedManualShipmentAsync(
            N(customer), selection, _bed.ShipmentRepo.GetById(shipment)!, ShipmentDecision.ShipNow);

        decision.Problem.Should().Be("Satış senkronu, oturum veya müşteri değişti. Kargo durumunu dosyadan kontrol edin.");
        Server.CommandCalls.Should().ContainSingle();
        _bed.ShipmentRepo.GetById(shipment)!.Status.Should().Be(ShipmentStatus.Pending);
    }

    [Fact]
    public async Task Baglama_yaniti_baska_hesaba_uygulanmaz_ve_yonerge_gonderilmez()
    {
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        Server.DuringPush = endpoint =>
        {
            if (endpoint == FakeSalesServer.SalesCommands)
                _bankState.CurrentBankState = _bankState.CurrentBankState! with { AccountId = Guid.NewGuid() };
        };

        var attached = await _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.RecipientPays, selection, [Pick(selection, order)]);

        attached.AttachApplied.Should().BeTrue("sunucu eski kapsamın komutunu uyguladı");
        attached.DirectiveApplied.Should().BeFalse();
        attached.Warning.Should().Be("Satış senkronu, oturum veya müşteri değişti. Kargo durumunu dosyadan kontrol edin.");
        Server.CommandCalls.Should().ContainSingle();
        _bed.LabelRepo.GetById(N(order))!.ShipmentId.Should().BeNull();
    }

    [Fact]
    public async Task Cevrimdisi_veya_guncelleme_reddi_yerel_kargo_yazmaz_ve_kuyruga_girmez()
    {
        var (_, customer, order) = await _bed.RemoteLabelAsync();
        var selection = _router.GetManualShipmentCandidates(N(customer));
        Server.MinClientVersion = "99.0.0";
        var update = await _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.Normal, selection, [Pick(selection, order)]);

        update.CommandStatus.Should().Be(SalesCommandStatus.ClientUpdateRequired);
        _bed.UpdatePrompts.Should().Be(1);
        Server.CommandCalls.Should().ContainSingle();

        var fresh = _router.GetManualShipmentCandidates(N(customer));
        Server.Offline = true;
        var offline = await _router.RunSelectedManualShipmentAsync(
            N(customer), ShipmentDirective.RecipientPays, fresh, [Pick(fresh, order)]);

        offline.CommandStatus.Should().Be(SalesCommandStatus.Offline);
        offline.Warning.Should().Contain("doğrulanamadı");
        Server.CommandCalls.Should().ContainSingle();
        _bed.LabelRepo.GetById(N(order))!.ShipmentId.Should().BeNull();
        _bed.Scalar<int>("SELECT COUNT(*) FROM Shipment").Should().Be(0);
        _bed.Pending.List().Should().BeEmpty();
    }
}
