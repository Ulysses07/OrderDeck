using System.Data;
using System.Text.Json;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sales;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Tests.App;
using OrderDeck.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.Tests.Sync;

/// <summary>
/// Dekontun kargo adımı ve eşik kararı yönlendiriciden (W2-08; spec 2026-10-13 §5.3 "Dekont kargo adımı" ve "Eşik
/// çekmecesi kararı", §5.8 "Dekont kaydı", §7.1–§7.3). 2026-10-19'dan beri adım "Gelen Ödemeler" çekmecesinden yürür ve
/// hiçbir <c>Payment</c> satırı yazılmaz. Mod On'da <c>attach-shipment</c> seçilen siparişlerin donmuş sürümlerini,
/// <c>shipment-decision</c> dosya kararını gönderir
/// (beklenen sürüm aynanın <c>ServerVersion</c>'ı); yanıt kilit altında aynaya iner, yerel <c>Shipment</c>'a hiç
/// yazılmaz. Mod Off'ta bugünkü yerel sıra, ağsız ve eşzamanlı. Sunucu <see cref="FakeSalesServer"/>, çekmeceler
/// gerçek WPF içerikleriyle kurulur (STA) ve operatörün seçimi ViewModel'lerine yazılır.
/// </summary>
public sealed class DekontShipmentCommandTests : IDisposable
{
    /// <summary>Çekmeceler: içerik STA'da kurulur, ViewModel'e operatörün seçimi yazılır.</summary>
    internal sealed class Drawers : IDrawerService
    {
        public List<string> Titles { get; } = new();
        public ShipmentDirective? Directive { get; set; }
        public ShipmentDecision? Decision { get; set; }
        public Queue<ShipmentDecision?>? Decisions { get; set; }

        public Action? BeforeDecision { get; set; }
        public Action? BeforeDirective { get; init; }
        public Func<ShipmentOrderSelectionViewModel, bool>? SelectOrders { get; set; }
        public List<ShipmentOrderSelectionViewModel> Selections { get; } = new();
        public ShipmentThresholdDialogViewModel? Threshold { get; private set; }
        public List<ShipmentThresholdDialogViewModel> Thresholds { get; } = new();

        public Task<bool> ShowAsync(string title, Func<Drawer, object> buildContent)
        {
            Titles.Add(title);
            object? context = null;
            var error = ThemeTestHost.RunOnSta(() => context = ((FrameworkElement)buildContent(new Drawer(title))).DataContext);
            if (error is not null) throw new InvalidOperationException(error);
            switch (context)
            {
                case ShipmentDirectiveDialogViewModel directive:
                    BeforeDirective?.Invoke();
                    directive.ChosenDirective = Directive;
                    break;
                case ShipmentOrderSelectionViewModel selection:
                    Selections.Add(selection);
                    if (SelectOrders is { } select) return Task.FromResult(select(selection));
                    if (!selection.AreAllSelected) selection.ToggleAll();
                    return Task.FromResult(selection.TrySubmit(selection.AllowedDecisions.Single()));
                case ShipmentThresholdDialogViewModel threshold:
                    Threshold = threshold;
                    Thresholds.Add(threshold);
                    BeforeDecision?.Invoke();
                    threshold.ChosenDecision = Decisions is null ? Decision
                        : Decisions.Count > 0 ? Decisions.Dequeue() : null;
                    break;
            }
            return Task.FromResult(true);
        }

        public bool CloseTop() => false;
    }

    // Yalnız verildiği deponun kip okumasını keser. Diğer depolar gerçek bağlantılarını kullanır.
    internal sealed class ModeReads(IDbConnectionFactory db) : IDbConnectionFactory
    {
        public bool FailNext { get; set; }
        public bool Unavailable { get; set; }
        public Action? AfterNextRead { get; set; }

        public IDbConnection Open()
        {
            if (FailNext || Unavailable)
            {
                FailNext = false;
                throw new InvalidOperationException("Kip okunamadı.");
            }
            var inner = db.Open();
            if (AfterNextRead is not { } afterRead) return inner;
            AfterNextRead = null;
            var connection = new Mock<IDbConnection>();
            connection.SetupGet(c => c.State).Returns(() => inner.State);
            connection.SetupGet(c => c.ConnectionString).Returns(() => inner.ConnectionString);
            connection.Setup(c => c.CreateCommand()).Returns(inner.CreateCommand);
            connection.Setup(c => c.Dispose()).Callback(() =>
            {
                inner.Dispose();
                afterRead();
            });
            return connection.Object;
        }
    }

    private readonly SalesEditTestBed _bed = new();
    private readonly ModeReads _modeReads;
    private readonly SalesEditRouter _router;
    private readonly SelectedManualShipmentTests.BankState _bankState;

    public DekontShipmentCommandTests()
    {
        _bankState = new SelectedManualShipmentTests.BankState
        {
            CurrentBankState = SelectedManualShipmentTests.Observe(_bed),
        };
        _modeReads = new ModeReads(_bed.Db);
        _router = SelectedManualShipmentTests.CreateRouter(_bed, _bankState, _modeReads);
    }

    public void Dispose() => _bed.Dispose();

    private FakeSalesServer Server => _bed.Server;

    private static string N(Guid id) => id.ToString("N");

    private DekontEkleViewModel Vm(string amount, IDrawerService? drawers = null,
        Microsoft.Extensions.Logging.ILogger<DekontEkleViewModel>? log = null,
        OrderDeck.App.Services.PaymentRequestService? paymentRequest = null, bool routed = true) =>
        new(_bed.Customers, _bed.Sessions,
            new PaymentMatcherService(_bed.LabelRepo, _bed.Shipping), _bed.Shipments, _bed.Shipping,
            log ?? NullLogger<DekontEkleViewModel>.Instance, paymentRequest, drawers ?? new Drawers(), routed ? _router : null)
        {
            AmountText = amount, CustomerPlatform = "tiktok", CustomerUsername = "alici_ornek",
        };

    /// <summary>Gelen Ödemeler çekmecesi (2026-10-19) hiçbir <c>Payment</c> satırı yazmaz; kargo adımı yine çalışır.</summary>
    private int PaymentRows() => _bed.Scalar<int>("SELECT COUNT(*) FROM Payment");

    /// <summary>Yerel ayar ve lisans geneli ayar aynı değerde: mod Off yereli, mod On lisans genelini okur (spec
    /// 2026-10-13 §6.2). Kaynağın ayrımını <see cref="Mod_On_esik_ve_cekmecenin_esik_metni_lisans_geneli_ayardan"/>
    /// sınar.</summary>
    private void Threshold(decimal threshold, decimal fee)
    {
        _bed.Settings.Shipping.FreeShippingThreshold = threshold;
        _bed.Settings.Shipping.ShippingFee = fee;
        _bed.LicenseShipping(threshold, fee);
    }

    private static string PayloadString(FakeSalesServer.PushCall call, string name) =>
        call.Command.Payload!.Value.GetProperty(name).ToString();

    private int ShipmentRows() => _bed.Scalar<int>("SELECT COUNT(*) FROM Shipment");

    // ── mod On: attach-shipment ────────────────────────────────────────────

    [Fact]
    public async Task Mod_On_dekont_yalniz_secilen_siparisi_baglar_ve_Odendi_gosterir()
    {
        var (session, customer, order) = await _bed.RemoteLabelAsync(150m);
        var other = _bed.RemoteOrder(session, customer, 80m);
        await _bed.PullAsync();
        _bed.ModeOn();
        var before = _bed.Local(order);
        var drawers = new Drawers
        {
            SelectOrders = selection =>
            {
                foreach (var row in selection.Groups.SelectMany(g => g.Products))
                    row.IsSelected = row.Order.Id == order;
                return selection.TrySubmit(selection.AllowedDecisions.Single());
            },
        };
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeTrue();

        Server.Faults.Should().BeEmpty();
        Server.ManualCandidateCalls.Should().BeEmpty();
        drawers.Titles.Should().Equal("Ödenen siparişleri seç");
        vm.ErrorMessage.Should().BeNull();
        var call = Server.CommandCalls.Should().ContainSingle().Subject;
        call.Command.Kind.Should().Be("attach-shipment");
        call.Command.Payload!.Value.GetProperty("subset").GetBoolean().Should().BeTrue();
        PayloadString(call, "customerId").Should().Be(N(customer), "yerel asıl Id");
        call.Command.Expected!.Select(e => (e!.OrderId, e.Version)).Should().Equal([(order, 1)],
            "seçilmiş sipariş ve görülen sunucu sürümü");
        var proposed = Guid.Parse(PayloadString(call, "proposedShipmentId"));

        var label = _bed.LabelRepo.GetById(N(order))!;
        label.ShipmentId.Should().Be(N(proposed), "yanıtın satırı kilit altında yazıldı (ABORT yok)");
        _bed.LabelRepo.GetById(N(other))!.ShipmentId.Should().BeNull();
        var after = _bed.Local(order);
        after.SyncedAt.Should().Be(before.SyncedAt, "akış öğesi gibi: gönderim kuyruğuna dokunulmaz (DM8)");
        after.Revision.Should().Be(before.Revision);
        var mirror = _bed.ShipmentRepo.GetById(N(proposed))!;
        mirror.Status.Should().Be(ShipmentStatus.Pending);
        mirror.CumulativeAmount.Should().Be(150m);
        mirror.ServerVersion.Should().Be(Server.Shipment(proposed)!.Version);
        mirror.SyncedAt.Should().NotBeNull("ayna onaylı: shipments/sync'e girmez");
        vm.ShipmentWarning.Should().BeNull();
        PaymentRows().Should().Be(0, "Gelen Ödemeler Payment yazmaz");

        var printed = new PrintedLabelsViewModel(_bed.LabelRepo);
        printed.Load(N(session), withPaymentStatus: false);
        printed.Rows.Should().ContainSingle(r => r.Id == N(order))
            .Which.Status.Should().Be(PrintedLabelStatus.Paid, "Basılanlar: dosyaya bağlı etiket ödendi");
    }

    [Fact]
    public async Task Aday_seciminden_vazgecmek_ve_baglamadan_kapatmak_ayri_sonuclardir()
    {
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { SelectOrders = _ => false };
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeFalse("vazgeçince form açık kalır");
        drawers.SelectOrders = selection => selection.TryCloseWithoutAttach();
        (await vm.SaveAsync()).Should().BeTrue("bağlamadan kapatma formu kapatır");

        drawers.Selections.Should().HaveCount(2);
        Server.CommandCalls.Should().BeEmpty();
        _bed.LabelRepo.GetById(N(order))!.ShipmentId.Should().BeNull();
        ShipmentRows().Should().Be(0);
        PaymentRows().Should().Be(0);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Gonderimden_once_vazgecince_sonraki_mod_okuma_hatasi_formda_gosterilir(bool on, bool shortage)
    {
        Threshold(shortage ? 1000m : 100m, 60m);
        string customer;
        if (on)
        {
            customer = N((await _bed.RemoteLabelAsync(150m)).Customer);
            _bed.ModeOn();
        }
        else
        {
            customer = N(Guid.NewGuid());
            _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        }
        var drawers = new Drawers { Directive = null, SelectOrders = _ => false };
        var vm = Vm("150", drawers);
        vm.CustomerUsername = _bed.Customers.GetById(customer)!.Username;

        Assert.False(await vm.SaveAsync());
        Assert.Equal(shortage ? "Kargo Ücreti Eksik" : "Ödenen siparişleri seç", Assert.Single(drawers.Titles));
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.ShipmentWarning);
        Assert.Empty(Server.CommandCalls);
        Assert.Equal(0, ShipmentRows());

        _modeReads.FailNext = true;
        vm.RefreshManualShipmentContext();
        Assert.False(_modeReads.FailNext);
        Assert.Equal(SalesCommandMessages.ManualShipmentModeUnreadable, vm.ErrorMessage);
    }

    private void AdvertiseCandidateProof() =>
        _bankState.CurrentBankState = _bankState.CurrentBankState! with { SupportsManualShipmentCandidateProof = true };

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task Elle_gir_sunucu_kaniti_ile_odenmisi_ayirir_ve_yalniz_dogrulanani_secer(
        bool omitThird, bool canSuggestSelection, bool expectedMark)
    {
        Threshold(1000m, 0m);
        var (session, customer, unpaid) = await _bed.RemoteLabelAsync(150m);
        var paid = _bed.RemoteOrder(session, customer, 30m);
        var third = _bed.RemoteOrder(session, customer, 20m);
        await _bed.PullAsync();
        _bed.ModeOn();
        AdvertiseCandidateProof();

        var rows = new[] { (Id: unpaid, Paid: false), (Id: paid, Paid: true), (Id: third, Paid: false) }
            .Where(row => !omitThird || row.Id != third)
            .Select(row => new { orderId = row.Id, version = Server.Order(row.Id)!.Version, sessionId = session,
                paidRequest = row.Paid });
        Server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200,
            JsonSerializer.Serialize(new { orders = rows, canSuggestSelection }));
        var drawers = new Drawers { SelectOrders = _ => false };

        (await Vm("170", drawers).SaveAsync()).Should().BeFalse();

        Server.ManualCandidateCalls.Should().ContainSingle().Which.CustomerId.Should().Be(N(customer));
        var group = drawers.Selections.Should().ContainSingle().Subject.Groups.Should().ContainSingle().Subject;
        group.PaidRequests.Should().ContainSingle().Which.Order.Id.Should().Be(paid);
        group.PaidRequests.Should().OnlyContain(row => !row.IsSelected);
        group.Products.Should().Contain(row => row.Order.Id == unpaid && row.IsSelected == expectedMark);
        if (omitThird)
            group.BlockedOrders.Should().Contain(row => row.Order.Id == third && !row.CanSelect);
        Server.CommandCalls.Should().BeEmpty();
    }

    [Fact]
    public async Task Aday_kaniti_sunucudan_okunamazsa_form_acik_ve_yazimsiz_kalir()
    {
        await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        AdvertiseCandidateProof();
        Server.EnqueueStatus(FakeSalesServer.ManualShipmentCandidates, 503);
        var drawers = new Drawers { SelectOrders = _ => false };
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeFalse();

        drawers.Selections.Should().BeEmpty();
        drawers.Titles.Should().BeEmpty();
        vm.ErrorMessage.Should().Be("Sipariş adayları sunucudan doğrulanamadı. Bağlantıyı kontrol edip yeniden kaydedin.");
        vm.ShipmentWarning.Should().BeNull();
        Server.CommandCalls.Should().BeEmpty();
        ShipmentRows().Should().Be(0);
    }

    [Fact]
    public async Task Kuyrukta_bekleyen_odenmis_siparis_secilemez_ama_odenmis_bilgisi_kalir()
    {
        var (session, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        AdvertiseCandidateProof();
        var id = N(order);
        _bed.Sender.Enqueue(_bed.Commands.Cancel([id], Guid.NewGuid().ToString("N")), [id]);
        Server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200, JsonSerializer.Serialize(new
        {
            canSuggestSelection = true,
            orders = new[] { new { orderId = order, version = Server.Order(order)!.Version, sessionId = session,
                paidRequest = true } },
        }));
        var drawers = new Drawers { SelectOrders = _ => false };

        Assert.False(await Vm("150", drawers).SaveAsync());

        var selection = Assert.Single(drawers.Selections);
        var blocked = Assert.Single(Assert.Single(selection.Groups).BlockedOrders);
        Assert.True(blocked.Order.PaidRequest);
        Assert.False(blocked.CanSelect);
        Assert.Equal(0m, selection.ProductTotal);
        Assert.Empty(Server.CommandCalls);
    }

    [Fact]
    public async Task Eski_alt_kume_desteginde_operator_secer_ve_otomatik_on_isaret_konmaz()
    {
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers
        {
            SelectOrders = selection =>
            {
                selection.CanSubmit.Should().BeFalse();
                var row = selection.Groups.Single().Products.Single();
                row.CanSelect.Should().BeTrue();
                row.IsSelected = true;
                return selection.TrySubmit(selection.AllowedDecisions.Single());
            },
        };

        (await Vm("150", drawers).SaveAsync()).Should().BeTrue();

        var write = Server.CommandCalls.Should().ContainSingle().Subject;
        write.Command.Expected!.Should().ContainSingle().Which!.OrderId.Should().Be(order);
        Server.ManualCandidateCalls.Should().BeEmpty();
        Server.Faults.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task Tek_yayin_on_isareti_uygun_ucret_satirlarini_dogru_secer(
        bool sameStream, bool paidRequest, bool expectFee)
    {
        Threshold(1000m, 60m);
        var (firstStream, customer, order) = await _bed.RemoteLabelAsync(150m);
        var feeStream = sameStream ? firstStream : _bed.RemoteSession();
        var fee = _bed.RemoteOrder(feeStream, customer, 60m);
        Server.MutateOrder(fee, row => row with { IsShippingFee = true });
        await _bed.PullAsync();
        _bed.ModeOn();
        AdvertiseCandidateProof();
        Server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200, JsonSerializer.Serialize(new
        {
            canSuggestSelection = true,
            orders = new[]
            {
                new { orderId = order, version = Server.Order(order)!.Version, sessionId = firstStream, paidRequest = false },
                new { orderId = fee, version = Server.Order(fee)!.Version, sessionId = feeStream, paidRequest },
            },
        }));
        var drawers = new Drawers { SelectOrders = vm => vm.TrySubmit(vm.AllowedDecisions.Single()) };

        Assert.True(await Vm("210", drawers).SaveAsync());

        var selection = Assert.Single(drawers.Selections);
        var product = Assert.Single(selection.Groups.SelectMany(group => group.Products));
        var shipping = Assert.Single(selection.Groups.SelectMany(group => group.ShippingFees));
        Assert.Equal(order, product.Order.Id);
        Assert.True(product.IsSelected);
        Assert.Equal(fee, shipping.Order.Id);
        Assert.True(shipping.CanSelect);
        Assert.Equal(expectFee, shipping.IsSelected);
        Assert.Equal("Ödenmemişlerin hepsi bu yayında", selection.PreMarkNotice);
        Assert.Equal(150m, selection.ProductTotal);
        Assert.Equal(60m, selection.ShippingFee);
        Assert.Equal(0m, selection.Difference);
        var command = Assert.Single(Server.CommandCalls).Command;
        Assert.Equal("attach-shipment", command.Kind);
        Assert.True(command.Payload!.Value.GetProperty("subset").GetBoolean());
        var expected = new List<FakeSalesServer.ExpectedBody> { new(order, product.Order.Version) };
        if (expectFee) expected.Add(new(fee, shipping.Order.Version));
        command.Expected.Should().BeEquivalentTo(expected);
        Assert.NotNull(Server.Order(order)!.Row.ShipmentId);
        Assert.Equal(expectFee ? Server.Order(order)!.Row.ShipmentId : null, Server.Order(fee)!.Row.ShipmentId);
        Assert.Empty(Server.Faults);
    }

    [Theory]
    [InlineData("170", 40)]
    [InlineData("210", null)]
    public async Task Dogrulama_sirasinda_alici_oder_kalkarsa_borc_yenilenir(string amount, int? shortBy)
    {
        Threshold(1000m, 60m);
        var (session, customer, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        _bed.Customers.SetRecipientPaysActive(N(customer), true);
        AdvertiseCandidateProof();
        Server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200, JsonSerializer.Serialize(new
        {
            canSuggestSelection = true,
            orders = new[] { new { orderId = order, version = Server.Order(order)!.Version,
                sessionId = session, paidRequest = false } },
        }));
        var drawers = new Drawers { SelectOrders = _ => false };
        var proof = Server.Hold(FakeSalesServer.ManualShipmentCandidates);
        var save = Vm(amount, drawers).SaveAsync();
        try
        {
            await proof.Arrived.WaitAsync(TestPatience.Upper);
            _bed.Customers.SetRecipientPaysActive(N(customer), false);
        }
        finally { proof.Release(); }

        Assert.False(await save);
        var selection = Assert.Single(drawers.Selections);
        Assert.False(selection.CanSubmit);
        Assert.Null(selection.PreMarkNotice);
        Assert.Equal((decimal?)shortBy, selection.ShortBy);
        var product = Assert.Single(Assert.Single(selection.Groups).Products);
        Assert.False(product.IsSelected);
        product.IsSelected = true;
        Assert.Equal(60m, selection.ShippingFee);
        Assert.Equal(-(decimal)(shortBy ?? 0), selection.Difference);
        Assert.Empty(Server.CommandCalls);
        Assert.Empty(Server.Faults);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Yonerge_sonrasi_alici_odemeli_isareti_yalniz_gecerli_musteriye_yazilir(bool scrubbed)
    {
        Threshold(500m, 50m);
        var (_, customer, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var vm = Vm("150", new Drawers { Directive = ShipmentDirective.RecipientPays });
        var count = 0;
        Server.DuringPush = endpoint =>
        {
            if (scrubbed && endpoint == FakeSalesServer.SalesCommands && Interlocked.Increment(ref count) == 2)
                _bed.Customers.ScrubPersonalData(N(customer));
        };

        (await vm.SaveAsync()).Should().BeTrue("kargo bağı ve yönerge sunucuda kaydedildi");

        Server.CommandCalls.Select(call => call.Command.Kind).Should().Equal("attach-shipment", "shipment-decision");
        Server.Order(order)!.Row.ShipmentId.Should().NotBeNull();
        Assert.Equal(!scrubbed, _bed.Customers.GetById(N(customer))!.RecipientPaysActive);
        if (scrubbed) Assert.Contains("işareti", vm.ShipmentWarning);
        else Assert.Null(vm.ShipmentWarning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Elle_gir_kapatma_ve_isaret_yazma_hatasinda_ham_anahtari_gunluge_yazmaz(bool closeWithoutAttach)
    {
        Threshold(500m, 50m);
        var customer = $"Yerel/Alıcı+{Guid.NewGuid():N}";
        var session = _bed.LocalSession(ended: false);
        var label = _bed.LocalLabel(session, customer, 150m);
        _bed.Exec("UPDATE Label SET ServerVersion = 1 WHERE Id = @label", new { label });
        var replica = _bed.Envelope.ReplicaId;
        Server.SeedSession(Guid.Parse(session), SalesEditTestBed.T0, null, owner: replica);
        var row = _bed.LabelRepo.GetById(label)!;
        Server.SeedOrder(new FakeSalesServer.OrderBody(Guid.Parse(label), Guid.Parse(session), customer,
            row.Platform, row.Username, row.DisplayName, row.MessageText, row.Code, row.Price,
            DateTimeOffset.FromUnixTimeSeconds(row.AddedAt), DateTimeOffset.FromUnixTimeSeconds(row.PrintedAt!.Value),
            null, null, false, false, false, null, null, null, null, null, null, null, null, null),
            version: 1, origin: replica);
        _bed.Exec("""
            CREATE TRIGGER IsaretHatasi BEFORE UPDATE OF RecipientPaysActive ON Customer
            WHEN NEW.RecipientPaysActive = 1
            BEGIN SELECT RAISE(ABORT, 'İşaret yazılamadı'); END;
            """);
        _bed.ModeOn();
        var log = new CapturingLogger<DekontEkleViewModel>();
        var drawers = new Drawers { Directive = ShipmentDirective.RecipientPays };
        if (closeWithoutAttach) drawers.SelectOrders = selection => selection.TryCloseWithoutAttach();
        var vm = Vm("150", drawers, log: log);
        vm.CustomerUsername = _bed.Customers.GetById(customer)!.Username;

        Assert.True(await vm.SaveAsync());

        if (closeWithoutAttach)
        {
            Assert.Empty(Server.CommandCalls);
            Assert.Contains("bağlamadan kapatıldı", Assert.Single(log.Entries).Message);
        }
        else
        {
            Assert.Contains("işareti", vm.ShipmentWarning);
            Assert.Contains("işareti yazılamadı", Assert.Single(log.Warnings).Message);
        }
        foreach (var entry in log.Entries)
            Assert.DoesNotContain(customer, entry.Full);
    }

    [Fact]
    public async Task Baglama_yola_ciktiktan_sonra_ucret_degisirse_onayli_yonerge_yine_gonderilir()
    {
        Threshold(1000m, 60m);
        var (_, customer, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        Server.DuringPush = endpoint =>
        {
            if (endpoint == FakeSalesServer.SalesCommands && Server.CommandCalls.Count == 1)
                _bed.Customers.SetRecipientPaysActive(N(customer), true);
        };

        Assert.True(await Vm("150", new Drawers { Directive = ShipmentDirective.Hold }).SaveAsync());
        Assert.Equal(new[] { "attach-shipment", "shipment-decision" }, Server.CommandCalls.Select(c => c.Command.Kind));
        Assert.NotNull(Server.Order(order)!.Row.ShipmentId);
        Assert.Empty(Server.Faults);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task On_baglama_sonrasi_kisi_okunamazsa_kayit_basarili_kalir(bool cancelled)
    {
        Threshold(1000m, 60m);
        var (_, customer, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var db = new Mock<IDbConnectionFactory>();
        db.Setup(d => d.Open()).Returns(() => _bed.Db.Open());
        var vm = new DekontEkleViewModel(new CustomerRepository(db.Object), _bed.Sessions,
            new PaymentMatcherService(_bed.LabelRepo, _bed.Shipping), _bed.Shipments, _bed.Shipping,
            NullLogger<DekontEkleViewModel>.Instance, drawers: new Drawers(), editor: _router)
        {
            CustomerPlatform = "tiktok", CustomerUsername = _bed.Customers.GetById(N(customer))!.Username, AmountText = "210",
        };
        Exception failure = cancelled ? new OperationCanceledException() : new InvalidOperationException("Kişi okunamadı.");
        Server.DuringPush = endpoint =>
        {
            if (endpoint == FakeSalesServer.SalesCommands)
                db.Setup(d => d.Open()).Throws(failure);
        };

        Assert.True(await vm.SaveAsync());
        Assert.Null(vm.ErrorMessage);
        Assert.Equal("Siparişler bağlandı. Kargo durumunu dosyadan kontrol edin.", vm.ShipmentWarning);
        Assert.Equal("attach-shipment", Assert.Single(Server.CommandCalls).Command.Kind);
        Assert.NotNull(Server.Order(order)!.Row.ShipmentId);
        Assert.NotNull(_bed.LabelRepo.GetById(N(order))!.ShipmentId);
    }

    [Fact]
    public async Task Baglama_yaniti_beklerken_form_degismisse_onceki_yonerge_gonderilmez()
    {
        Threshold(500m, 50m);
        var (_, customer, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Directive = ShipmentDirective.RecipientPays };
        var vm = Vm("150", drawers);
        var posted = 0;
        Server.DuringPush = endpoint =>
        {
            if (endpoint == FakeSalesServer.SalesCommands && Interlocked.Increment(ref posted) == 1)
                vm.AmountText = "151";
        };

        (await vm.SaveAsync()).Should().BeTrue("onaylanmış bağın sonucu korunur");

        Server.CommandCalls.Select(call => call.Command.Kind).Should().Equal("attach-shipment");
        Server.Order(order)!.Row.ShipmentId.Should().NotBeNull();
        _bed.Customers.GetById(N(customer))!.RecipientPaysActive.Should().BeFalse();
        drawers.Titles.Should().Equal("Kargo Ücreti Eksik", "Ödenen siparişleri seç");
        vm.ErrorMessage.Should().BeNull();
        vm.ShipmentWarning.Should().Be("Siparişler bağlandı. Ödeme formu veya müşteri bilgisi değişti. Kargo durumunu dosyadan kontrol edin.");
        PaymentRows().Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Off_son_okumadan_sonra_donem_degisirse_isaret_ve_bag_yazilmaz(bool enable)
    {
        Threshold(1000m, 60m);
        var customer = N(Guid.NewGuid());
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        _bed.Exec("UPDATE SalesSyncState SET ModeSeenAt = 100 WHERE Id = 1");
        var drawers = new Drawers
        {
            Directive = ShipmentDirective.RecipientPays,
            BeforeDirective = () => _modeReads.AfterNextRead = () =>
                _bed.Exec("UPDATE SalesSyncState SET Mode = @mode, ModeSeenAt = 200 WHERE Id = 1",
                    new { mode = enable ? 1 : 0 }),
        };
        var vm = Vm("150", drawers);
        vm.CustomerUsername = _bed.Customers.GetById(customer)!.Username;
        var before = _bed.Snapshot();

        Assert.False(await vm.SaveAsync());
        Assert.Equal(200L, _bed.Scalar<long>("SELECT ModeSeenAt FROM SalesSyncState WHERE Id = 1"));
        Assert.Equal(new[] { "Kargo Ücreti Eksik" }, drawers.Titles);
        Assert.Equal(!enable, vm.ShowLocalAttachWarning);
        Assert.Contains("yeniden", vm.ErrorMessage);
        Assert.Null(vm.ShipmentWarning);
        Assert.Equal(before, _bed.Snapshot());
        Assert.False(_bed.Customers.GetById(customer)!.RecipientPaysActive);
        Assert.Null(_bed.LabelRepo.GetById(label)!.ShipmentId);
        Assert.Empty(Server.CommandCalls);
        Assert.Equal(0, PaymentRows());
    }

    [Fact]
    public async Task Off_yonerge_acikken_gecici_mod_okuma_hatasi_basarili_kaydi_degistirmez()
    {
        Threshold(1000m, 60m);
        var customer = N(Guid.NewGuid());
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        DekontEkleViewModel? vm = null;
        var drawers = new Drawers
        {
            Directive = ShipmentDirective.RecipientPays,
            BeforeDirective = () =>
            {
                _modeReads.FailNext = true;
                vm!.RefreshManualShipmentContext();
            },
        };
        vm = Vm("150", drawers);
        vm.CustomerUsername = _bed.Customers.GetById(customer)!.Username;

        Assert.True(await vm.SaveAsync());
        Assert.Equal("Kargo Ücreti Eksik", Assert.Single(drawers.Titles));
        Assert.False(_modeReads.FailNext);
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.ShipmentWarning);
        Assert.True(_bed.Customers.GetById(customer)!.RecipientPaysActive);
        Assert.Equal(1, ShipmentRows());
        var shipment = _bed.LabelRepo.GetById(label)!.ShipmentId;
        Assert.NotNull(shipment);
        Assert.Equal(ShipmentStatus.RecipientPays, _bed.ShipmentRepo.GetById(shipment)!.Status);
        _modeReads.FailNext = true;
        vm.RefreshManualShipmentContext();
        Assert.False(_modeReads.FailNext);
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.ShipmentWarning);
        Assert.Empty(Server.CommandCalls);
    }

    private DekontEkleViewModel OffForm(string customer, ShipmentService shipments, Drawers drawers) =>
        new(_bed.Customers, _bed.Sessions, new PaymentMatcherService(_bed.LabelRepo, _bed.Shipping),
            shipments, _bed.Shipping, NullLogger<DekontEkleViewModel>.Instance, drawers: drawers,
            editor: SelectedManualShipmentTests.CreateRouter(_bed, _bankState, shipments: shipments))
        {
            CustomerPlatform = "tiktok", CustomerUsername = _bed.Customers.GetById(customer)!.Username, AmountText = "150",
        };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Off_yazma_islemi_baslatilamazsa_form_ve_girdiler_korunur(bool recipientPays)
    {
        Threshold(recipientPays ? 1000m : 100m, 60m);
        var customer = N(Guid.NewGuid());
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        // Okumalar gerçek veritabanına gider. Yalnız kargo yazıcısı kilidi alamaz.
        var connection = new Mock<IDbConnection>();
        connection.Setup(c => c.BeginTransaction()).Throws(new Microsoft.Data.Sqlite.SqliteException("Yazma kilidi alınamadı.", 5));
        var db = new Mock<IDbConnectionFactory>();
        // Formun hesap dökümü önizlemesi (Görev 14) de bu depodan okur: her açılan bağlantı kapanmalı.
        var opened = 0;
        db.Setup(d => d.Open()).Returns(connection.Object).Callback(() => opened++);
        var shipments = new ShipmentService(new ShipmentRepository(db.Object), _bed.LabelRepo, _bed.Customers, _bed.Shipping);
        var drawers = new Drawers { Directive = ShipmentDirective.RecipientPays };
        var vm = OffForm(customer, shipments, drawers);
        var before = _bed.Snapshot();

        Assert.False(await vm.SaveAsync());
        connection.Verify(c => c.BeginTransaction(), Times.Once());
        connection.Verify(c => c.Dispose(), Times.Exactly(opened));
        if (recipientPays) Assert.Equal("Kargo Ücreti Eksik", Assert.Single(drawers.Titles));
        else Assert.Empty(drawers.Titles);
        Assert.StartsWith("Kaydetme başarısız", vm.ErrorMessage);
        Assert.Null(vm.ShipmentWarning);
        Assert.True(vm.CanSave);
        Assert.Equal("150", vm.AmountText);
        Assert.Equal(_bed.Customers.GetById(customer)!.Username, vm.CustomerUsername);
        Assert.Equal(before, _bed.Snapshot());
        Assert.False(_bed.Customers.GetById(customer)!.RecipientPaysActive);
        Assert.Null(_bed.LabelRepo.GetById(label)!.ShipmentId);
        Assert.Equal(0, ShipmentRows());
        Assert.Empty(Server.CommandCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Off_musteri_isareti_yazilamazsa_form_girdileri_korunur(bool routed)
    {
        Threshold(1000m, 60m);
        var customer = N(Guid.NewGuid());
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        var username = _bed.Customers.GetById(customer)!.Username;
        var vm = Vm("150", new Drawers { Directive = ShipmentDirective.RecipientPays }, routed: routed);
        vm.CustomerUsername = username;
        _bed.Exec("""
            CREATE TRIGGER IsaretHatasi BEFORE UPDATE OF RecipientPaysActive ON Customer
            WHEN NEW.RecipientPaysActive = 1
            BEGIN SELECT RAISE(ABORT, 'İşaret yazılamadı'); END;
            """);
        var before = _bed.Snapshot();

        Assert.False(await vm.SaveAsync());
        Assert.StartsWith("Kaydetme başarısız", vm.ErrorMessage);
        Assert.Null(vm.ShipmentWarning);
        Assert.False(vm.IsSaving);
        Assert.True(vm.CanSave);
        Assert.Equal(username, vm.CustomerUsername);
        Assert.Equal("150", vm.AmountText);
        Assert.Equal(before, _bed.Snapshot());
        Assert.False(_bed.Customers.GetById(customer)!.RecipientPaysActive);
        Assert.Null(_bed.LabelRepo.GetById(label)!.ShipmentId);
        Assert.Equal(0, ShipmentRows());
        Assert.Empty(Server.CommandCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Off_alici_odemeli_isareti_ve_kargo_ayni_islemde_yazilir(bool failAttach)
    {
        Threshold(1000m, 60m);
        var customer = N(Guid.NewGuid());
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        var vm = Vm("150", new Drawers { Directive = ShipmentDirective.RecipientPays });
        vm.CustomerUsername = _bed.Customers.GetById(customer)!.Username;
        var before = _bed.Snapshot();
        if (failAttach)
            _bed.Exec("""
                CREATE TRIGGER BaglamaHatasi BEFORE UPDATE OF ShipmentId ON Label
                WHEN NEW.ShipmentId IS NOT NULL
                BEGIN SELECT RAISE(ABORT, 'Bağlama hatası'); END;
                """);

        Assert.True(await vm.SaveAsync());
        if (failAttach)
        {
            Assert.NotNull(vm.ShipmentWarning);
            Assert.Equal(before, _bed.Snapshot());
        }
        else
        {
            Assert.Null(vm.ShipmentWarning);
            Assert.True(_bed.Customers.GetById(customer)!.RecipientPaysActive);
            var id = _bed.LabelRepo.GetById(label)!.ShipmentId;
            Assert.NotNull(id);
            Assert.Equal(ShipmentStatus.RecipientPays, _bed.ShipmentRepo.GetById(id)!.Status);
        }
        Assert.Empty(Server.CommandCalls);
    }

    [Theory]
    [InlineData("aday")]
    [InlineData("kip")]
    [InlineData("bildirim")]
    [InlineData("yönerge")]
    public async Task Okuma_hatasi_gosterilen_Off_veya_On_donemini_degistirmez(string failure)
    {
        var on = failure is "aday" or "bildirim";
        var drawers = new Drawers();
        Guid order;
        string customer;
        if (on)
        {
            var remote = await _bed.RemoteLabelAsync(150m);
            order = remote.Order;
            customer = N(remote.Customer);
            _bed.ModeOn();
        }
        else
        {
            customer = N(Guid.NewGuid());
            order = Guid.Parse(_bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m));
            if (failure == "yönerge")
            {
                Threshold(1000m, 60m);
                var first = true;
                drawers = new Drawers
                {
                    Directive = ShipmentDirective.RecipientPays,
                    BeforeDirective = () =>
                    {
                        _modeReads.FailNext = first;
                        first = false;
                    },
                };
            }
        }
        _bed.Exec("UPDATE SalesSyncState SET ModeSeenAt = 100 WHERE Id = 1");
        var vm = Vm("150", drawers);
        vm.CustomerUsername = _bed.Customers.GetById(customer)!.Username;
        var before = _bed.Snapshot();
        if (failure == "aday")
        {
            _bankState.BeforeRead = () =>
            {
                _bankState.BeforeRead = null;
                throw new InvalidOperationException("Aday okunamadı.");
            };
        }
        else if (failure != "yönerge") _modeReads.FailNext = true;

        if (failure == "bildirim") vm.RefreshManualShipmentContext();
        else Assert.False(await vm.SaveAsync());
        Assert.Equal(!on, vm.ShowLocalAttachWarning);
        Assert.Contains("okunamadı", vm.ErrorMessage);
        Assert.DoesNotContain("senkronu değişti", vm.ErrorMessage);
        if (failure == "yönerge") Assert.Equal("Kargo Ücreti Eksik", Assert.Single(drawers.Titles));
        else Assert.Empty(drawers.Titles);
        Assert.Empty(Server.CommandCalls);
        Assert.Equal(before, _bed.Snapshot());

        Assert.True(await vm.SaveAsync());
        Assert.Null(vm.ErrorMessage);
        Assert.Null(vm.ShipmentWarning);
        Assert.NotNull(_bed.LabelRepo.GetById(N(order))!.ShipmentId);
        if (on)
        {
            Assert.Single(drawers.Selections);
            Assert.Equal(order, Assert.Single(Assert.Single(Server.CommandCalls).Command.Expected!)!.OrderId);
        }
        else Assert.Empty(Server.CommandCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task On_moduna_gecis_veya_yeni_On_donemi_secimden_once_yeniden_kaydet_ister(bool openedOn)
    {
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        if (openedOn) _bed.ModeOn();
        var drawers = new Drawers();
        var vm = Vm("150", drawers);
        Assert.Equal(!openedOn, vm.ShowLocalAttachWarning);

        _bed.ModeOn();
        if (openedOn) _bed.Exec("UPDATE SalesSyncState SET ModeSeenAt = 200 WHERE Id = 1");
        var before = _bed.Snapshot();
        Assert.False(await vm.SaveAsync());
        Assert.False(vm.ShowLocalAttachWarning);
        Assert.Contains("yeniden", vm.ErrorMessage);
        Assert.Empty(drawers.Titles);
        Assert.Empty(Server.CommandCalls);
        Assert.Equal(before, _bed.Snapshot());

        Assert.True(await vm.SaveAsync());
        Assert.Single(drawers.Selections);
        Assert.Equal(order, Assert.Single(Assert.Single(Server.CommandCalls).Command.Expected!)!.OrderId);
        Assert.NotNull(Server.Order(order)!.Row.ShipmentId);
    }

    [Fact]
    public async Task Acilista_mod_okunamazsa_Off_uyarisi_gorulmeden_yerel_baglama_yapilmaz()
    {
        var customer = N(Guid.NewGuid());
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        _modeReads.FailNext = true;
        var vm = Vm("150");
        vm.CustomerUsername = _bed.Customers.GetById(customer)!.Username;
        Assert.False(vm.ShowLocalAttachWarning);
        var before = _bed.Snapshot();

        Assert.False(await vm.SaveAsync());
        Assert.True(vm.ShowLocalAttachWarning);
        Assert.Contains("yeniden", vm.ErrorMessage);
        Assert.DoesNotContain("senkronu değişti", vm.ErrorMessage);
        Assert.Equal(before, _bed.Snapshot());
        Assert.True(await vm.SaveAsync());
        Assert.NotNull(_bed.LabelRepo.GetById(label)!.ShipmentId);
        Assert.Empty(Server.CommandCalls);
    }

    [Fact]
    public async Task Off_baglama_sonrasi_ilk_esik_okumasi_hata_verirse_yeniden_kayit_istenmez()
    {
        Threshold(100m, 50m);
        var customer = N(Guid.NewGuid());
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        // Eşleştirme ve form sağlıklı. Bağlama kalıcı olduktan sonra havuzun eşik hesabı kesilir.
        var reads = new ModeReads(_bed.Db) { FailNext = true };
        var shipping = new ShippingSettingsProvider(new SalesSyncStateRepository(reads), _bed.Settings);
        var shipments = new ShipmentService(_bed.ShipmentRepo, _bed.LabelRepo, _bed.Customers, shipping);
        var drawers = new Drawers();
        var vm = OffForm(customer, shipments, drawers);

        Assert.True(await vm.SaveAsync());
        Assert.False(reads.FailNext);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal("Siparişler bağlandı. Ücretsiz kargo kararını kargo dosyasından verin.", vm.ShipmentWarning);
        Assert.Empty(drawers.Titles);
        Assert.Equal(1, ShipmentRows());
        var id = _bed.LabelRepo.GetById(label)!.ShipmentId;
        Assert.NotNull(id);
        var shipment = _bed.ShipmentRepo.GetById(id)!;
        Assert.Equal(ShipmentStatus.Pending, shipment.Status);
        Assert.Equal(150m, shipment.CumulativeAmount);
        Assert.Empty(Server.CommandCalls);
    }

    [Fact]
    public async Task Off_yalniz_iptal_edilmis_etikette_ilk_esik_hatasi_baglama_bildirmez()
    {
        Threshold(100m, 50m);
        var customer = N(Guid.NewGuid());
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        _bed.LabelRepo.MarkCancelled([label], 800, "İptal");
        var reads = new ModeReads(_bed.Db) { FailNext = true };
        var shipping = new ShippingSettingsProvider(new SalesSyncStateRepository(reads), _bed.Settings);
        var shipments = new ShipmentService(_bed.ShipmentRepo, _bed.LabelRepo, _bed.Customers, shipping);
        var drawers = new Drawers();
        var vm = OffForm(customer, shipments, drawers);

        Assert.True(await vm.SaveAsync());
        Assert.False(reads.FailNext);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal("Kargo durumunu dosyadan kontrol edin.", vm.ShipmentWarning);
        Assert.Empty(drawers.Titles);
        Assert.Null(_bed.LabelRepo.GetById(label)!.ShipmentId);
        Assert.Equal(1, ShipmentRows());
        var shipment = _bed.ShipmentRepo.GetOpenByCustomerForRow(customer)!;
        Assert.Equal(ShipmentStatus.Pending, shipment.Status);
        Assert.Equal(0m, shipment.CumulativeAmount);
        Assert.Empty(Server.CommandCalls);
    }

    [Theory]
    [InlineData("çekmece")]
    [InlineData("kip")]
    [InlineData("form")]
    public async Task Off_onceden_baglanmis_etikette_esik_sorunu_yeni_baglama_bildirmez(string failure)
    {
        Threshold(100m, 50m);
        var customer = N(Guid.NewGuid());
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        var editor = new LocalShipmentEditor(_bed.Shipments, _bed.Customers);
        var first = await editor.RunLocalManualShipmentAsync(customer, ShipmentDirective.Normal, null);
        Assert.True(first.AttachApplied);
        var id = _bed.LabelRepo.GetById(label)!.ShipmentId;
        Assert.NotNull(id);

        var drawers = new Drawers { Decision = ShipmentDecision.ShipNow };
        var vm = Vm("150", drawers);
        vm.CustomerUsername = _bed.Customers.GetById(customer)!.Username;
        drawers.BeforeDecision = () =>
        {
            if (failure == "çekmece") throw new InvalidOperationException("Eşik sorusu açılamadı.");
            if (failure == "kip") _modeReads.FailNext = true;
            if (failure == "form") vm.AmountText = "151";
        };

        Assert.True(await vm.SaveAsync());
        Assert.Single(drawers.Thresholds);
        Assert.False(_modeReads.FailNext);
        Assert.Null(vm.ErrorMessage);
        Assert.DoesNotContain("Siparişler bağlandı", vm.ShipmentWarning);
        Assert.Contains("dosyadan kontrol edin", vm.ShipmentWarning);
        Assert.Equal(1, ShipmentRows());
        Assert.Equal(id, _bed.LabelRepo.GetById(label)!.ShipmentId);
        var shipment = _bed.ShipmentRepo.GetById(id)!;
        Assert.Equal(ShipmentStatus.Pending, shipment.Status);
        Assert.Equal(150m, shipment.CumulativeAmount);
        Assert.Empty(Server.CommandCalls);
    }

    [Fact]
    public async Task Off_baglama_sonrasi_esik_icin_mod_okunamazsa_kayit_basarili_kalir()
    {
        Threshold(100m, 50m);
        var customer = N(Guid.NewGuid());
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        var drawers = new Drawers();
        // Eşleştirme ve bağlama kendi ayarlarını okur. Yalnız sorunun eşik metni için okuma kesilir.
        var reads = new ModeReads(_bed.Db) { FailNext = true };
        var shipping = new ShippingSettingsProvider(new SalesSyncStateRepository(reads), _bed.Settings);
        var vm = new DekontEkleViewModel(_bed.Customers, _bed.Sessions,
            new PaymentMatcherService(_bed.LabelRepo, _bed.Shipping), _bed.Shipments, shipping,
            NullLogger<DekontEkleViewModel>.Instance, drawers: drawers, editor: _router)
        {
            CustomerPlatform = "tiktok", CustomerUsername = _bed.Customers.GetById(customer)!.Username, AmountText = "150",
        };

        Assert.True(await vm.SaveAsync());
        Assert.False(reads.FailNext);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal("Siparişler bağlandı. Ücretsiz kargo kararını kargo dosyasından verin.", vm.ShipmentWarning);
        Assert.Empty(drawers.Titles);
        Assert.Equal(1, ShipmentRows());
        var shipment = _bed.LabelRepo.GetById(label)!.ShipmentId;
        Assert.NotNull(shipment);
        Assert.Equal(ShipmentStatus.Pending, _bed.ShipmentRepo.GetById(shipment)!.Status);
        Assert.Empty(Server.CommandCalls);
    }

    [Fact]
    public async Task Off_esik_cekmece_hatasi_kalici_baglamayi_basarisiz_gostermez()
    {
        Threshold(100m, 50m);
        var customer = N(Guid.NewGuid());
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        var drawers = new Drawers { BeforeDecision = () => throw new InvalidOperationException("Eşik sorusu açılamadı.") };
        var vm = Vm("150", drawers);
        vm.CustomerUsername = _bed.Customers.GetById(customer)!.Username;

        Assert.True(await vm.SaveAsync());
        Assert.Single(drawers.Thresholds);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal("Siparişler bağlandı. Ücretsiz kargo kararını kargo dosyasından verin.", vm.ShipmentWarning);
        Assert.Equal(1, ShipmentRows());
        var id = _bed.LabelRepo.GetById(label)!.ShipmentId;
        Assert.NotNull(id);
        Assert.Equal(ShipmentStatus.Pending, _bed.ShipmentRepo.GetById(id)!.Status);
        Assert.Empty(Server.CommandCalls);
    }

    [Fact]
    public async Task Off_esigi_acikken_mod_On_olursa_yeni_kipte_karar_gonderilmez()
    {
        Threshold(100m, 50m);
        _bed.ModeOff();
        var session = _bed.LocalSession(ended: false);
        var customer = Guid.NewGuid().ToString("N");
        var label = _bed.LocalLabel(session, customer, 150m);
        var drawers = new Drawers { Decision = ShipmentDecision.ShipNow, BeforeDecision = () => _bed.ModeOn() };
        var vm = Vm("150", drawers);
        vm.CustomerUsername = _bed.Customers.GetById(customer)!.Username;

        (await vm.SaveAsync()).Should().BeTrue();

        drawers.Thresholds.Should().ContainSingle();
        Server.CommandCalls.Should().BeEmpty();
        var shipmentId = _bed.LabelRepo.GetById(label)!.ShipmentId;
        shipmentId.Should().NotBeNull();
        _bed.ShipmentRepo.GetById(shipmentId!)!.Status.Should().Be(ShipmentStatus.Pending);
        vm.ShipmentWarning.Should().Be("Siparişler bağlandı. Satış senkronu, oturum veya müşteri değişti. Kargo durumunu dosyadan kontrol edin.");
        PaymentRows().Should().Be(0);
    }

    // ── mod On: yönerge ve eşik kararı ─────────────────────────────────────

    [Fact]
    public async Task Esige_ulasan_havuz_cekmeceyi_acar_karar_shipment_decision_beklenen_surumle_gider()
    {
        Threshold(100m, 50m);
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        long? mirrorVersionAtDecision = null;
        int? serverVersionAtDecision = null;
        var drawers = new Drawers { Decision = ShipmentDecision.ShipNow };
        Server.DuringPush = endpoint =>
        {
            if (endpoint != FakeSalesServer.SalesCommands || Server.CommandCalls.Count != 2) return;
            var shipment = _bed.LabelRepo.GetById(N(order))!.ShipmentId!;
            mirrorVersionAtDecision = _bed.ShipmentRepo.GetById(shipment)!.ServerVersion;
            serverVersionAtDecision = Server.Shipment(Guid.Parse(shipment))!.Version;
        };
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeTrue();

        drawers.Titles.Should().Equal("Ödenen siparişleri seç", "Ücretsiz Kargo Hakkı");
        drawers.Selections.Should().ContainSingle();
        drawers.Threshold!.CumulativeAmount.Should().Be(150m, "eşik attach-shipment yanıtının havuzuyla");
        var calls = Server.CommandCalls;
        calls.Select(c => c.Command.Kind).Should().Equal("attach-shipment", "shipment-decision");
        var shipmentId = _bed.LabelRepo.GetById(N(order))!.ShipmentId!;
        PayloadString(calls[1], "shipmentId").Should().Be(Guid.Parse(shipmentId).ToString());
        PayloadString(calls[1], "decision").Should().Be("ship-now");
        var expectedVersion = calls[1].Command.Payload!.Value.GetProperty("expectedVersion").GetInt32();
        expectedVersion.Should().Be((int)mirrorVersionAtDecision!.Value, "beklenen sürüm aynanın ServerVersion'ı");
        expectedVersion.Should().Be(serverVersionAtDecision);
        _bed.ShipmentRepo.GetById(shipmentId)!.Status.Should().Be(ShipmentStatus.Shipped);
        Server.Shipment(Guid.Parse(shipmentId))!.Row.Status.Should().Be("shipped");
        vm.ShipmentWarning.Should().BeNull();
        vm.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task Mod_On_esik_ve_cekmecenin_esik_metni_lisans_geneli_ayardan()
    {
        // Spec 2026-10-13 §6.2 (Y4): yerel eşik 200 (150'lik havuz altında kalırdı), lisans geneli 140. Eşik
        // değerlendirmesi de çekmecenin eşik metni de lisans geneli ayardan.
        _bed.Settings.Shipping.FreeShippingThreshold = 200m;
        _bed.Settings.Shipping.ShippingFee = 50m;
        _bed.LicenseShipping(140m, 50m, version: 4);
        await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Decision = ShipmentDecision.ShipNow };
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeTrue();

        drawers.Titles.Should().Equal("Ödenen siparişleri seç", "Ücretsiz Kargo Hakkı");
        drawers.Threshold!.FreeShippingThreshold.Should().Be(140m);
        drawers.Threshold.ThresholdText.Should().Be("140,00 TL");
        drawers.Threshold.CumulativeAmount.Should().Be(150m);
        vm.ErrorMessage.Should().BeNull();
        vm.ShipmentWarning.Should().BeNull();
    }

    [Fact]
    public async Task Kaydetme_surerken_ikinci_Kaydet_zinciri_yeniden_kosturmaz()
    {
        // 2026-10-19'a kadar referans no tekrar kontrolü çift tıklamayı da durduruyordu: Payment satırı ilk tıklamada,
        // ilk await'ten önce yazılırdı, ikinci tıklama "zaten kayıtlı" alırdı. Mod On'da attach-shipment ağda
        // beklerken çekmece en üstte ve Kaydet etkin; WPF çift tıklamada Click'i iki kez yükseltir. Koruma yoksa
        // ikinci tıklama zinciri baştan koşturur: ikinci attach-shipment, ikinci eşik çekmecesi, ikinci karar.
        Threshold(100m, 50m);
        await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Decision = ShipmentDecision.ShipNow };
        using var release = new ManualResetEventSlim();
        var commands = 0;
        Server.DuringPush = endpoint =>
        {
            // İlk komut (attach-shipment) ikinci tıklamadan sonrasına kadar yanıtlanmaz.
            if (endpoint == FakeSalesServer.SalesCommands && Interlocked.Increment(ref commands) == 1)
                release.Wait(TimeSpan.FromSeconds(10));
        };
        var vm = Vm("150", drawers);

        Task<bool> first, second;
        bool firstPending, canSaveWhileSaving;
        try
        {
            first = vm.SaveAsync();
            firstPending = !first.IsCompleted;
            canSaveWhileSaving = vm.CanSave;
            second = vm.SaveAsync();
        }
        finally
        {
            release.Set();
        }
        var secondResult = await second;
        var firstResult = await first;

        firstPending.Should().BeTrue("mod On'da kargo adımı ağda bekliyor");
        secondResult.Should().BeFalse("zincir zaten sürüyor: ikinci tıklama çekmeceyi kapatmaz");
        firstResult.Should().BeTrue();
        Server.CommandCalls.Select(c => c.Command.Kind).Should().Equal(["attach-shipment", "shipment-decision"],
            "zincir bir kez koştu");
        drawers.Titles.Should().Equal("Ödenen siparişleri seç", "Ücretsiz Kargo Hakkı");
        drawers.Thresholds.Should().ContainSingle("eşik çekmecesi bir kez açıldı");
        drawers.Selections.Should().ContainSingle();
        canSaveWhileSaving.Should().BeFalse("kaydetme sürerken Kaydet pasif");
        vm.CanSave.Should().BeTrue("zincir bitti: form yeniden kullanılabilir");
        vm.ShipmentWarning.Should().BeNull();
        vm.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task Hold_yonergesi_cekmecesiz_shipment_decision_gonderir()
    {
        Threshold(1000m, 60m);
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Directive = ShipmentDirective.Hold };
        var vm = Vm("150", drawers);                                       // kargo ücreti eksik

        (await vm.SaveAsync()).Should().BeTrue();

        drawers.Titles.Should().Equal("Kargo Ücreti Eksik", "Ödenen siparişleri seç");
        drawers.Selections.Should().ContainSingle();
        drawers.Thresholds.Should().BeEmpty("Hold kararı eşik çekmecesi açmaz");
        var calls = Server.CommandCalls;
        calls.Select(c => c.Command.Kind).Should().Equal("attach-shipment", "shipment-decision");
        PayloadString(calls[1], "decision").Should().Be("hold");
        var shipmentId = _bed.LabelRepo.GetById(N(order))!.ShipmentId!;
        _bed.ShipmentRepo.GetById(shipmentId)!.Status.Should().Be(ShipmentStatus.Held);
        Server.Shipment(Guid.Parse(shipmentId))!.Row.Status.Should().Be("held");
        vm.ErrorMessage.Should().BeNull();
        vm.ShipmentWarning.Should().BeNull();
        PaymentRows().Should().Be(0, "yönerge yalnız dosyada; eskiden Payment satırına da yazılıyordu");
    }

    [Fact]
    public async Task Kargo_Ucreti_Eksik_cekmecesinden_vazgecilirse_hicbir_sey_yazilmaz_komut_gitmez()
    {
        Threshold(1000m, 60m);
        var (_, customer, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Directive = null };                    // Vazgeç
        var vm = Vm("150", drawers);                                       // kargo ücreti eksik

        (await vm.SaveAsync()).Should().BeFalse("çekmece açık kalır, form düzeltilebilsin");

        drawers.Titles.Should().Equal(["Kargo Ücreti Eksik"]);
        Server.CommandCalls.Should().BeEmpty("vazgeçince kargo adımı başlamaz");
        PaymentRows().Should().Be(0);
        ShipmentRows().Should().Be(0);
        _bed.LabelRepo.GetById(N(order))!.ShipmentId.Should().BeNull();
        _bed.Customers.GetById(N(customer))!.RecipientPaysActive.Should().BeFalse();
        vm.ShipmentWarning.Should().BeNull();
        vm.CanSave.Should().BeTrue("form yeniden kaydedilebilir");
    }

    [Theory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task On_baglama_sonrasi_esik_karari_hatasinda_yalniz_dosya_kontrolu_onerilir(int status)
    {
        Threshold(100m, 50m);
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers
        {
            Decision = ShipmentDecision.ShipNow,
            BeforeDecision = () => Server.EnqueueStatus(FakeSalesServer.Commands, status),
        };
        var vm = Vm("150", drawers);

        Assert.True(await vm.SaveAsync());
        Assert.Null(vm.ErrorMessage);
        Assert.Equal("Siparişler bağlandı. Kargo kararının sonucunu kargo dosyasından kontrol edin.", vm.ShipmentWarning);
        Assert.Single(drawers.Thresholds);
        Assert.Equal(new[] { "attach-shipment", "shipment-decision" }, Server.CommandCalls.Select(c => c.Command.Kind));
        var shipment = Assert.IsType<Guid>(Server.Order(order)!.Row.ShipmentId);
        Assert.Equal("pending", Server.Shipment(shipment)!.Row.Status);
        Assert.Equal(N(shipment), _bed.LabelRepo.GetById(N(order))!.ShipmentId);
    }

    [Fact]
    public async Task Kargolanmis_dosyaya_karar_satir_ici_uyari_ayna_guncel_dosyayla_tazelenir()
    {
        Threshold(100m, 50m);
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Decision = ShipmentDecision.Hold };
        drawers.BeforeDecision = () =>
        {
            // Operatör çekmecedeyken başka bilgisayar dosyayı kargoladı.
            var shipment = Guid.Parse(_bed.LabelRepo.GetById(N(order))!.ShipmentId!);
            Server.MutateShipment(shipment, s => s with { Status = "shipped", ShippedAt = SalesEditTestBed.T0.AddHours(3) });
        };
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeTrue();

        Server.CommandCalls.Select(c => c.Command.Kind).Should().Equal("attach-shipment", "shipment-decision");
        drawers.Titles.Should().Equal("Ödenen siparişleri seç", "Ücretsiz Kargo Hakkı");
        Server.Order(order)!.Row.ShipmentId.Should().NotBeNull();
        vm.ErrorMessage.Should().BeNull();
        vm.ShipmentWarning.Should().Be("Siparişler bağlandı. " +
            SalesCommandMessages.ShipmentDecisionFailed(SalesCommandMessages.ShipmentShippedDecision));
        var shipmentId = _bed.LabelRepo.GetById(N(order))!.ShipmentId!;
        _bed.ShipmentRepo.GetById(shipmentId)!.Status.Should().Be(ShipmentStatus.Shipped,
            "ret currentShipments taşır: ayna tazelenir");
    }

    /// <summary>Çekmece açıkken başka bilgisayar dosyayı değiştirir (bir kez): kararın beklenen sürümü bayatlar.</summary>
    private Action ChangeOnceWhileDrawerOpen(Guid order, Func<FakeSalesServer.ShipmentBody, FakeSalesServer.ShipmentBody> change)
    {
        var done = false;
        return () =>
        {
            if (done) return;
            done = true;
            Server.MutateShipment(Guid.Parse(_bed.LabelRepo.GetById(N(order))!.ShipmentId!), change);
        };
    }

    [Fact]
    public async Task Bayat_dosya_surumunde_karar_sessizce_yeniden_denenmez_ayna_tazelenir_plan_yeniden_gosterilir()
    {
        Threshold(100m, 50m);
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Decisions = new([ShipmentDecision.ShipNow, null]) };
        drawers.BeforeDecision = ChangeOnceWhileDrawerOpen(order,
            s => s with { Status = "held", HeldAt = SalesEditTestBed.T0.AddHours(2), CumulativeAmount = 180m });
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeTrue();

        Server.CommandCalls.Select(c => c.Command.Kind).Should().Equal(["attach-shipment", "shipment-decision"],
            "ikinci çekmeceden vazgeçildiğinde yeniden karar gönderilmez");
        drawers.Titles.Should().Equal("Ödenen siparişleri seç", "Ücretsiz Kargo Hakkı", "Ücretsiz Kargo Hakkı");
        drawers.Thresholds.Should().HaveCount(2);
        drawers.Thresholds[0].Notice.Should().BeNull();
        drawers.Thresholds[0].CumulativeAmount.Should().Be(150m);
        var renewed = drawers.Thresholds[1];
        renewed.Notice.Should().Be(SalesCommandMessages.Stale);
        renewed.CumulativeAmount.Should().Be(180m);
        var updatedFile = renewed.Context!.Shipment!;
        updatedFile.Status.Should().Be(ShipmentStatus.Held);
        vm.ErrorMessage.Should().BeNull();
        vm.ShipmentWarning.Should().Be("Siparişler bağlandı. " +
            SalesCommandMessages.ShipmentDecisionFailed(SalesCommandMessages.Stale));
        var shipmentId = _bed.LabelRepo.GetById(N(order))!.ShipmentId!;
        var mirror = _bed.ShipmentRepo.GetById(shipmentId)!;
        mirror.Status.Should().Be(ShipmentStatus.Held);
        mirror.ServerVersion.Should().Be(Server.Shipment(Guid.Parse(shipmentId))!.Version);
        updatedFile.Id.Should().Be(shipmentId);
        updatedFile.ServerVersion.Should().Be(mirror.ServerVersion);
        Server.Order(order)!.Row.ShipmentId.Should().Be(Guid.Parse(shipmentId));
    }

    [Fact]
    public async Task Acik_esik_karari_aynaya_inen_yeni_dosya_surumunu_kendiliginden_kullanmaz()
    {
        Threshold(100m, 50m);
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Decisions = new([ShipmentDecision.ShipNow, null]) };
        drawers.BeforeDecision = () =>
        {
            if (drawers.Thresholds.Count > 1) return;
            var shipmentId = _bed.LabelRepo.GetById(N(order))!.ShipmentId!;
            var shownVersion = _bed.ShipmentRepo.GetById(shipmentId)!.ServerVersion;
            Server.MutateShipment(Guid.Parse(shipmentId), shipment =>
                shipment with { Status = "held", HeldAt = SalesEditTestBed.T0.AddHours(2) });
            _bed.PullAsync().GetAwaiter().GetResult();
            _bed.ShipmentRepo.GetById(shipmentId)!.ServerVersion.Should().Be(shownVersion + 1);
        };
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeTrue("bağlama zaten sunucuda tamamlandı");

        var shipmentId = _bed.LabelRepo.GetById(N(order))!.ShipmentId!;
        Server.Shipment(Guid.Parse(shipmentId))!.Row.Status.Should().Be("held");
        drawers.Titles.Should().Equal("Ödenen siparişleri seç", "Ücretsiz Kargo Hakkı", "Ücretsiz Kargo Hakkı");
        vm.ErrorMessage.Should().BeNull();
        vm.ShipmentWarning.Should().Be("Siparişler bağlandı. " +
            SalesCommandMessages.ShipmentDecisionFailed(SalesCommandMessages.Stale));
        var shown = drawers.Thresholds[0].Context!.Shipment!.ServerVersion;
        Server.CommandCalls[1].Command.Payload!.Value.GetProperty("expectedVersion").GetInt64().Should().Be(shown!.Value);
        drawers.Thresholds[1].Context!.Shipment!.ServerVersion.Should().Be(shown + 1);
        Server.CommandCalls.Select(call => call.Command.Kind).Should().Equal("attach-shipment", "shipment-decision");
    }

    [Fact]
    public async Task Bayat_karardan_sonra_yeniden_gosterilen_planda_verilen_karar_guncel_surumle_uygulanir()
    {
        Threshold(100m, 50m);
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Decisions = new([ShipmentDecision.Hold, ShipmentDecision.ShipNow]) };
        drawers.BeforeDecision = ChangeOnceWhileDrawerOpen(order,
            s => s with { Status = "held", HeldAt = SalesEditTestBed.T0.AddHours(2) });
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeTrue();

        drawers.Titles.Should().Equal("Ödenen siparişleri seç", "Ücretsiz Kargo Hakkı", "Ücretsiz Kargo Hakkı");
        drawers.Thresholds.Should().HaveCount(2);
        var renewed = drawers.Thresholds[1];
        renewed.Notice.Should().Be(SalesCommandMessages.Stale);
        var updatedFile = renewed.Context!.Shipment!;
        updatedFile.Status.Should().Be(ShipmentStatus.Held);
        var calls = Server.CommandCalls;
        calls.Select(c => c.Command.Kind).Should().Equal("attach-shipment", "shipment-decision", "shipment-decision");
        PayloadString(calls[1], "decision").Should().Be("hold");
        PayloadString(calls[2], "decision").Should().Be("ship-now");
        var version = calls[1].Command.Payload!.Value.GetProperty("expectedVersion").GetInt64();
        updatedFile.ServerVersion.Should().Be(version + 1);
        calls[2].Command.Payload!.Value.GetProperty("expectedVersion").GetInt64().Should().Be(version + 1);
        var shipmentId = _bed.LabelRepo.GetById(N(order))!.ShipmentId!;
        Server.Order(order)!.Row.ShipmentId.Should().Be(Guid.Parse(shipmentId));
        Server.Shipment(Guid.Parse(shipmentId))!.Row.Status.Should().Be("shipped");
        _bed.ShipmentRepo.GetById(shipmentId)!.Status.Should().Be(ShipmentStatus.Shipped);
        vm.ErrorMessage.Should().BeNull();
        vm.ShipmentWarning.Should().BeNull();
    }

    [Fact]
    public async Task Kargo_dosyasinda_sonradan_verilen_acik_karar_guncel_surumle_uygulanir()
    {
        Threshold(100m, 50m);
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Decisions = new([ShipmentDecision.ShipNow, null]) };
        drawers.BeforeDecision = ChangeOnceWhileDrawerOpen(order,
            s => s with { Status = "held", HeldAt = SalesEditTestBed.T0.AddHours(2) });
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeTrue();

        drawers.Titles.Should().Equal("Ödenen siparişleri seç", "Ücretsiz Kargo Hakkı", "Ücretsiz Kargo Hakkı");
        Server.CommandCalls.Select(c => c.Command.Kind).Should().Equal("attach-shipment", "shipment-decision");
        var shipmentId = _bed.LabelRepo.GetById(N(order))!.ShipmentId!;
        var currentVersion = Server.Shipment(Guid.Parse(shipmentId))!.Version;
        var settled = await _router.DecideShipmentAsync(shipmentId, ShipmentDecision.ShipNow);

        Server.CommandCalls.Select(c => c.Command.Kind).Should().Equal(
            ["attach-shipment", "shipment-decision", "shipment-decision"]);
        Server.CommandCalls[2].Command.Payload!.Value.GetProperty("expectedVersion").GetInt64().Should().Be(currentVersion);
        Server.Shipment(Guid.Parse(shipmentId))!.Row.Status.Should().Be("shipped");
        settled.Shipment!.Status.Should().Be(ShipmentStatus.Shipped);
        _bed.ShipmentRepo.GetById(shipmentId)!.Status.Should().Be(ShipmentStatus.Shipped);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Esik_cekmece_hatasi_uygulanmis_baglamayi_basarisiz_gostermez(int failingDrawer)
    {
        Threshold(100m, 50m);
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Decision = ShipmentDecision.ShipNow };
        drawers.BeforeDecision = () =>
        {
            if (drawers.Thresholds.Count == failingDrawer) throw new InvalidOperationException();
            var id = Server.Order(order)!.Row.ShipmentId!.Value;
            Server.MutateShipment(id, s => s with { Status = "held", HeldAt = SalesEditTestBed.T0.AddHours(2) });
        };
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeTrue();

        drawers.Thresholds.Should().HaveCount(failingDrawer);
        Server.CommandCalls.Select(c => c.Command.Kind).Should().Equal(failingDrawer == 1
            ? new[] { "attach-shipment" }
            : new[] { "attach-shipment", "shipment-decision" });
        var shipment = Server.Order(order)!.Row.ShipmentId!.Value;
        _bed.LabelRepo.GetById(N(order))!.ShipmentId.Should().Be(N(shipment));
        vm.ErrorMessage.Should().BeNull();
        vm.ShipmentWarning.Should().Be("Siparişler bağlandı. Eşik kararının sonucunu kargo dosyasından kontrol edin.");
    }

    [Fact]
    public async Task Ikinci_esik_karari_da_bayatlarsa_ucuncu_cekmece_acilmaz()
    {
        Threshold(100m, 50m);
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Decisions = new([ShipmentDecision.ShipNow, ShipmentDecision.ShipNow]) };
        drawers.BeforeDecision = () =>
        {
            var shipmentId = Guid.Parse(_bed.LabelRepo.GetById(N(order))!.ShipmentId!);
            Server.MutateShipment(shipmentId, s => s with { CumulativeAmount = s.CumulativeAmount + 10m });
        };
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeTrue();

        drawers.Titles.Should().Equal("Ödenen siparişleri seç", "Ücretsiz Kargo Hakkı", "Ücretsiz Kargo Hakkı");
        Server.CommandCalls.Select(c => c.Command.Kind).Should().Equal("attach-shipment", "shipment-decision", "shipment-decision");
        Server.Order(order)!.Row.ShipmentId.Should().NotBeNull();
        vm.ErrorMessage.Should().BeNull();
        vm.ShipmentWarning.Should().Be("Siparişler bağlandı. " +
            SalesCommandMessages.ShipmentDecisionFailed(SalesCommandMessages.Stale));
    }

    [Fact]
    public async Task Bayat_karardan_sonra_havuz_esigin_altindaysa_plan_yeniden_gosterilmez()
    {
        Threshold(100m, 50m);
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var drawers = new Drawers { Decision = ShipmentDecision.ShipNow };
        drawers.BeforeDecision = ChangeOnceWhileDrawerOpen(order, s => s with { CumulativeAmount = 60m });
        var vm = Vm("150", drawers);

        (await vm.SaveAsync()).Should().BeTrue();

        drawers.Thresholds.Should().ContainSingle("eşiğin altında karar sorulmaz (§7.2)");
        drawers.Titles.Should().Equal("Ödenen siparişleri seç", "Ücretsiz Kargo Hakkı");
        vm.ErrorMessage.Should().BeNull();
        Server.Order(order)!.Row.ShipmentId.Should().NotBeNull();
        Server.CommandCalls.Select(c => c.Command.Kind).Should().Equal(["attach-shipment", "shipment-decision"]);
        vm.ShipmentWarning.Should().Be("Siparişler bağlandı. " +
            SalesCommandMessages.ShipmentDecisionFailed(SalesCommandMessages.Stale));
    }

    [Fact]
    public async Task Kazandin_mesaji_kararin_yanitindaki_havuzu_soyler()
    {
        // Kişinin kabul edilmiş (türetilmemiş) eski açık dosyası 3000 ₺; yeni etiket 5300 ₺. Havuz ve mesaj 8300 ₺.
        Threshold(5000m, 150m);
        _bed.Settings.Payment.ShippingWonTemplate = "Tebrikler {ad}, {kumulatif_tutar} TL!";
        var (_, customer, _) = await _bed.RemoteLabelAsync(5300m);
        Server.SeedShipment(new FakeSalesServer.ShipmentBody(Guid.NewGuid(), N(customer), "held", 3000m,
            SalesEditTestBed.T0, SalesEditTestBed.T0, null), origin: Guid.NewGuid());
        _bed.Exec("UPDATE Customer SET Phone = @phone WHERE Id = @id", new { phone = TestPhone.NewE164(), id = N(customer) });
        _bed.ModeOn();
        var path = Path.Combine(Path.GetTempPath(), $"od-dekont-w2-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(path);
            store.Save(_bed.Settings);
            var launcher = new OrderDeck.Tests.Fakes.FakeUrlLauncher();
            var paymentRequest = new OrderDeck.App.Services.PaymentRequestService(store,
                new OrderDeck.Core.Customers.WhatsAppMessageBuilder(),
                launcher, PaymentRequestServiceTestHelpers.StubApiClient(),
                new PaymentRequestServiceTestHelpers.NullLicenseProvider(),
                new OrderDeck.Tests.Fakes.InMemoryPaymentJobStore(), _bed.Shipping);
            var drawers = new Drawers { Decision = ShipmentDecision.ShipNow };
            var vm = Vm("5300", drawers, paymentRequest: paymentRequest);

            (await vm.SaveAsync()).Should().BeTrue();

            drawers.Threshold!.CumulativeAmount.Should().Be(8300m);
            launcher.LaunchedUrls.Should().ContainSingle().Which.Should().Contain("8.300%2C00",
                "mesaj kararın kapsadığı dosyaların (U12) yanıttaki toplamını söyler");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    // ── mod On: bağlama başarısızsa form açık, uyarı satır içinde ───────────

    [Fact]
    public async Task Cevrimdisi_kargo_adimi_atlanir_uyari_hicbir_sey_yazilmaz_yerel_kargo_yazimi_denenmez()
    {
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        _bed.Online = false;
        var http = _bed.HttpCount;
        var log = new CapturingLogger<DekontEkleViewModel>();
        var drawers = new Drawers();
        var vm = Vm("150", drawers, log: log);

        (await vm.SaveAsync()).Should().BeFalse("form açık kalır");

        PaymentRows().Should().Be(0, "dekont kaydı kalktı: çevrimdışıyken de hiçbir şey yazılmaz");
        drawers.Titles.Should().BeEmpty();
        vm.ErrorMessage.Should().Be(SalesCommandMessages.Offline);
        vm.ShipmentWarning.Should().BeNull();
        _bed.HttpCount.Should().Be(http, "çevrimdışıyken istek gitmez");
        ShipmentRows().Should().Be(0);
        _bed.LabelRepo.GetById(N(order))!.ShipmentId.Should().BeNull();
        log.Warnings.Should().BeEmpty("yerel kargo yazımı denenmedi (mod On'da ABORT ederdi)");
    }

    [Fact]
    public async Task Baglanti_istekte_kopunca_uyari_ve_kayit_yerel_kargo_yazimi_yok()
    {
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        Server.Offline = true;
        var log = new CapturingLogger<DekontEkleViewModel>();
        var drawers = new Drawers();
        var vm = Vm("150", drawers, log: log);

        (await vm.SaveAsync()).Should().BeFalse();

        drawers.Titles.Should().Equal("Ödenen siparişleri seç");
        vm.ErrorMessage.Should().Be(SalesCommandMessages.DekontShipmentFailed(SalesCommandMessages.ManualShipmentUnconfirmed));
        vm.ShipmentWarning.Should().BeNull();
        _bed.LabelRepo.GetById(N(order))!.ShipmentId.Should().BeNull();
        Server.Order(order)!.Row.ShipmentId.Should().BeNull();
        PaymentRows().Should().Be(0);
        ShipmentRows().Should().Be(0);
        log.Warnings.Should().BeEmpty();
        _bed.Connectivity.IsOnline.Should().BeFalse("komutun ağ hatası bağlantı ölçüsüne işlendi");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Kayip_yanit_uyarisi_girdi_degisene_veya_yeni_kayda_kadar_korunur(bool edit)
    {
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        _bed.ModeOn();
        var vm = Vm("150");
        Server.LoseNextResponse(FakeSalesServer.Commands);

        Assert.False(await vm.SaveAsync());
        Assert.NotNull(Server.Order(order)!.Row.ShipmentId);
        var warning = SalesCommandMessages.DekontShipmentFailed(SalesCommandMessages.ManualShipmentUnconfirmed);
        Assert.Equal(warning, vm.ErrorMessage);
        _modeReads.FailNext = true;
        vm.RefreshManualShipmentContext();
        Assert.False(_modeReads.FailNext);
        Assert.Equal(warning, vm.ErrorMessage);

        _modeReads.FailNext = true;
        if (edit)
        {
            vm.AmountText = "151";
            vm.RefreshManualShipmentContext();
        }
        else Assert.False(await vm.SaveAsync());
        Assert.False(_modeReads.FailNext);
        Assert.Equal(SalesCommandMessages.ManualShipmentModeUnreadable, vm.ErrorMessage);
        Assert.Single(Server.CommandCalls);
    }

    [Fact]
    public async Task Komut_ucu_yoksa_guncelleme_gerekiyorsa_ya_da_kume_cok_buyukse_adim_atlanir_uyari_gosterilir()
    {
        var (_, _, order) = await _bed.RemoteLabelAsync(150m);
        var drawers = new Drawers();
        _bed.ModeOn();

        Server.EnqueueStatus(FakeSalesServer.Commands, 404);
        var missing = Vm("150", drawers);
        (await missing.SaveAsync()).Should().BeFalse();
        drawers.Titles.Should().Equal("Ödenen siparişleri seç");
        missing.ErrorMessage.Should().Be(SalesCommandMessages.DekontShipmentFailed(SalesCommandMessages.EndpointMissing));
        missing.ShipmentWarning.Should().BeNull();

        _bed.Connectivity.Report(SalesCommandStatus.Applied);              // uç yeniden denenebilir
        Server.MinClientVersion = "99.0.0";
        var update = Vm("150", drawers);
        (await update.SaveAsync()).Should().BeFalse();
        update.ErrorMessage.Should().Be(SalesCommandMessages.DekontShipmentFailed(SalesCommandMessages.ClientUpdateRequired));
        drawers.Titles.Should().Equal("Ödenen siparişleri seç", "Ödenen siparişleri seç");
        update.ShipmentWarning.Should().BeNull();

        Server.MinClientVersion = "0.9.11";
        Server.MaxAttachCandidates = 0;
        var tooMany = Vm("150", drawers);
        (await tooMany.SaveAsync()).Should().BeFalse();
        tooMany.ErrorMessage.Should().Be(SalesCommandMessages.DekontShipmentFailed(SalesCommandMessages.TooManyCandidates(1)));
        drawers.Titles.Should().Equal("Ödenen siparişleri seç", "Ödenen siparişleri seç", "Ödenen siparişleri seç");
        tooMany.ShipmentWarning.Should().BeNull();
        _bed.LabelRepo.GetById(N(order))!.ShipmentId.Should().BeNull();
        Server.Order(order)!.Row.ShipmentId.Should().BeNull();
        _bed.Scalar<int>("SELECT COUNT(*) FROM SalesConflictLog WHERE Kind = @kind",
            new { kind = SalesConflictLog.CommandTooManyCandidates }).Should().Be(1);

        ShipmentRows().Should().Be(0);
        PaymentRows().Should().Be(0);
    }

    // ── mod Off: bugünkü yerel yol ─────────────────────────────────────────

    [Theory]
    [InlineData(ShipmentDirective.Normal, null, ShipmentStatus.Pending)]
    [InlineData(ShipmentDirective.Hold, null, ShipmentStatus.Held)]
    [InlineData(ShipmentDirective.RecipientPays, null, ShipmentStatus.RecipientPays)]
    [InlineData(ShipmentDirective.Normal, ShipmentDecision.Hold, ShipmentStatus.Held)]
    [InlineData(ShipmentDirective.Normal, ShipmentDecision.ShipNow, ShipmentStatus.Shipped)]
    public async Task Off_kalirken_SaveAsync_yerel_kararlari_uygular(
        ShipmentDirective directive, ShipmentDecision? decision, ShipmentStatus expected)
    {
        _bed.ModeOff();
        Threshold(decision is null ? 1000m : 100m, 60m);
        var customer = N(Guid.NewGuid());
        var label = _bed.LocalLabel(_bed.LocalSession(ended: false), customer, 150m);
        var drawers = new Drawers { Directive = directive, Decision = decision };
        var vm = Vm(directive == ShipmentDirective.Normal && decision is null ? "210" : "150", drawers);
        vm.CustomerUsername = _bed.Customers.GetById(customer)!.Username;
        vm.ShowLocalAttachWarning.Should().BeTrue();

        (await vm.SaveAsync()).Should().BeTrue();

        vm.ShowLocalAttachWarning.Should().BeTrue();
        _bed.Scalar<int>("SELECT Mode FROM SalesSyncState WHERE Id = 1").Should().Be(0);
        if (decision is not null) drawers.Titles.Should().Equal("Ücretsiz Kargo Hakkı");
        else if (directive != ShipmentDirective.Normal) drawers.Titles.Should().Equal("Kargo Ücreti Eksik");
        else drawers.Titles.Should().BeEmpty();
        ShipmentRows().Should().Be(1);
        var shipmentId = _bed.LabelRepo.GetById(label)!.ShipmentId;
        shipmentId.Should().NotBeNull();
        var file = _bed.ShipmentRepo.GetById(shipmentId!)!;
        file.Status.Should().Be(expected);
        file.CumulativeAmount.Should().Be(150m);
        file.SyncedAt.Should().BeNull();
        _bed.Customers.GetById(customer)!.RecipientPaysActive.Should().Be(directive == ShipmentDirective.RecipientPays);
        vm.ErrorMessage.Should().BeNull();
        vm.ShipmentWarning.Should().BeNull();
        _bed.HttpCount.Should().Be(0);
        Server.CommandCalls.Should().BeEmpty();
        _bed.Pending.List().Should().BeEmpty();
        PaymentRows().Should().Be(0);
    }

    [Fact]
    public void Mod_Off_yonlendirici_bugunku_yerel_yolu_esZamanli_ve_agsiz_yurutur()
    {
        Threshold(100m, 50m);
        _bed.FixedUnixNow = 1_760_100_000L;
        var session = _bed.LocalSession(ended: false);
        var customer = Guid.NewGuid().ToString("N");
        var label = _bed.LocalLabel(session, customer, 150m);
        _bed.Exec("UPDATE Customer SET Platform = 'tiktok', Username = 'alici_ornek' WHERE Id = @customer", new { customer });
        var vm = Vm("150");

        var result = vm.TrySave();

        result.Kind.Should().Be(DekontEkleViewModel.SaveResultKind.Saved);
        result.ThresholdContext.Should().NotBeNull("mod Off'ta adım eşzamanlı biter, bağlam hemen döner");
        result.PendingShipmentStep.Should().BeNull();
        var shipment = _bed.LabelRepo.GetById(label)!.ShipmentId;
        shipment.Should().Be(result.ThresholdContext!.Shipment!.Id);
        _bed.ShipmentRepo.GetById(shipment!)!.SyncedAt.Should().BeNull("yerel dosya: shipments/sync gönderir");

        vm.ApplyShipmentDecision(shipment!, ShipmentDecision.ShipNow);

        _bed.ShipmentRepo.GetById(shipment!)!.Status.Should().Be(ShipmentStatus.Shipped, "karar eşzamanlı uygulandı");
        _bed.HttpCount.Should().Be(0, "mod Off'ta hiçbir istek gitmez");
        Server.CommandCalls.Should().BeEmpty();
    }

    [Fact]
    public void Mod_Off_yonlendiricinin_yazimi_yerel_duzenleyicininkiyle_birebir_ayni()
    {
        string Run(bool routed)
        {
            using var bed = new SalesEditTestBed { FixedUnixNow = 1_760_100_000L };
            bed.Settings.Shipping.FreeShippingThreshold = 100m;
            bed.Settings.Shipping.ShippingFee = 50m;
            var session = bed.LocalSession(ended: false, id: "yerel-yayin");
            bed.LocalLabel(session, "kisi-0001", 150m, id: "etiket-1");
            bed.LocalLabel(session, "kisi-0001", 40m, id: "etiket-2", tentative: true);
            bed.Exec("UPDATE Customer SET Platform = 'tiktok', Username = 'alici_ornek' WHERE Id = 'kisi-0001'");
            var vm = new DekontEkleViewModel(bed.Customers, bed.Sessions,
                new PaymentMatcherService(bed.LabelRepo, bed.Shipping), bed.Shipments, bed.Shipping,
                NullLogger<DekontEkleViewModel>.Instance, editor: routed ? bed.Router : null)
            {
                AmountText = "150", CustomerPlatform = "tiktok", CustomerUsername = "alici_ornek",
            };
            var ctx = vm.TrySave().ThresholdContext!;
            vm.ApplyShipmentDecision(ctx.Shipment!.Id, ShipmentDecision.Hold);
            bed.HttpCount.Should().Be(0);
            // Dosya Id'si ve veritabanının kopya kimliği her koşuda yeni: karşılaştırma için sabitlenir.
            return bed.Snapshot().Replace(ctx.Shipment.Id, "<dosya>")
                .Replace(bed.Scalar<string>("SELECT ReplicaId FROM _meta WHERE Id = 1"), "<kopya>");
        }

        Run(routed: true).Should().Be(Run(routed: false));
    }
}
