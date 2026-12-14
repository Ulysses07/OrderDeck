using System.Globalization;
using OrderDeck.App.Converters;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.Tests.ViewModels;

public sealed class BankTransferRevertViewModelTests
{
    private static readonly DateTimeOffset At = new(2026, 1, 2, 8, 0, 0, TimeSpan.Zero);
    private const string Uncertain = "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.";

    [Fact]
    public async Task Hareketi_silinmis_onay_null_jetonla_kendi_islem_Id_sini_kullanir()
    {
        var row = Row("autoapproved") with { TransactionDeleted = true };
        using var fixture = new Fixture(row);
        var vm = fixture.ViewModel;
        fixture.RevertReply = _ => Task.FromResult(Ok(new BankRevertResultDto(null, null, "pending", false, false, false)));
        vm.SelectedReasonCode = "data-subject-objection";

        await vm.RevertAsync();

        var call = Assert.Single(fixture.Reverts);
        Assert.Equal(fixture.OpenedScope, call.Scope);
        Assert.Equal(row.Id, call.Id);
        Assert.NotEqual(row.PaymentId, call.Id);
        Assert.Null(call.Request.DecisionRevision);
        Assert.Equal("data-subject-objection", call.Request.Reason);
        Assert.True(call.Request.RequestId is { } key && key != Guid.Empty);
        Assert.Equal(row.Id, Assert.Single(fixture.Refreshes).RemovedId);
        Assert.Equal("pending", vm.RevertResult?.PaymentStatus);
        Assert.Equal(0, fixture.DetailReads);
    }

    [Theory]
    [InlineData(false, "approved")]
    [InlineData(true, "closedbyreceipt")]
    public async Task Kapali_soruda_onay_geri_alinir(bool stopped, string decision)
    {
        var row = Row(decision);
        using var fixture = new Fixture(row, enabled: false, stopped: stopped);
        var vm = fixture.ViewModel;
        var unlink = decision == "closedbyreceipt";
        fixture.RevertReply = _ => Task.FromResult(Ok(Reverted() with { PaymentStatus = unlink ? "approved" : "rejected" }));

        Assert.Equal("Onaylanan havale", vm.Header);
        Assert.Equal(unlink ? "Bağı kaldır" : "Geri al", vm.RevertLabel);
        Assert.False(vm.CanRevert);
        vm.SelectedReasonCode = "wrong-customer";
        Assert.True(vm.CanRevert);

        await fixture.Detail.InitializeAsync();
        await vm.RevertAsync();

        var call = Assert.Single(fixture.Reverts);
        Assert.Equal(row.DecisionRevision, call.Request.DecisionRevision);
        Assert.Equal(row.Id, Assert.Single(fixture.Refreshes).RemovedId);
        Assert.Equal(unlink ? "Dekont bağı kaldırıldı." : "Havale onayı geri alındı.", vm.ResultMessage);
        Assert.Equal(0, fixture.DetailReads);
    }

    [Fact]
    public async Task GeriAlmaBeklerken_Durdurma_HareketiTemizlerSonucuKorur()
    {
        using var fixture = new Fixture(Row("approved") with { Description = "Maskeli açıklama" });
        var reply = Pending<BankApiResult<BankRevertResultDto>>();
        fixture.RevertReply = _ => reply.Task;
        fixture.ViewModel.SelectedReasonCode = "other";
        var sending = fixture.ViewModel.RevertAsync();
        fixture.CurrentScope = fixture.OpenedScope with
        {
            Bank = fixture.OpenedScope.Bank! with { Stopped = true, Enabled = false }
        };
        fixture.Detail.RefreshContext();
        fixture.ViewModel.RefreshContext();
        Assert.Null(fixture.Detail.OpenedItem.Description);
        Assert.False(Assert.Single(fixture.Reverts).Token.IsCancellationRequested);
        reply.SetResult(Ok(Reverted()));
        await sending;

        Assert.Equal("Havale onayı geri alındı.", Assert.Single(fixture.Refreshes).Message);
    }

    [Fact]
    public async Task Geri_alma_kargo_sonucu_false_iken_kesin_geri_dondu_demez()
    {
        using var fixture = new Fixture(Row("approved"));
        var vm = fixture.ViewModel;
        vm.SelectedReasonCode = "not-customer-payment";

        await vm.RevertAsync();

        Assert.Equal("Havale onayı geri alındı.", vm.ResultMessage);
        Assert.Equal(vm.ResultMessage, Assert.Single(fixture.Refreshes).Message);
        Assert.Equal(Reverted(), vm.RevertResult);
        Assert.Null(vm.RecipientPaysCustomerId);
    }

    [Fact]
    public void BosNormal_BoundDurumunda_BaglantiKurulduDemez()
    {
        // Bağlamadan kapatılan adım da aynı durumla gelir. Liste ve ayrıntı bağ bilgisi almaz.
        var row = Row("approved") with { ShipmentState = "bound" };
        using var fixture = new Fixture(row);
        var converter = new BankTransferShipmentStatusConverter();
        var status = converter.Convert([row, BankTransferLane.Approved], typeof(string), null!, CultureInfo.InvariantCulture);

        Assert.Equal("Kargo adımı tamamlandı", status);
        Assert.Equal("Kargo adımı tamamlandı", fixture.ViewModel.ShipmentStatus);
        Assert.Equal("bound", fixture.Detail.OpenedItem.ShipmentState);
    }

    [Fact]
    public async Task Onay_bilgileri_ve_sonuc_bayraklari_sunucudaki_anlamlariyla_gosterilir()
    {
        var customerId = Guid.NewGuid();
        var row = Row("autoapproved") with
        {
            ApprovedBy = "system",
            ApprovalSource = "bankauto",
            Customer = new BankCustomerRef(customerId.ToString("N"), null, null),
            ShipmentState = "waiting",
            ShipmentReason = "sessionlive",
            ShipmentDifference = 25.5m
        };
        using var fixture = new Fixture(row);
        fixture.RevertReply = _ => Task.FromResult(Ok(Reverted() with
        {
            ShipmentDecisionKept = true,
            Shipped = true,
            RecipientPaysFlagSet = true
        }));
        var vm = fixture.ViewModel;

        Assert.Equal("Otomatik onaylandı", vm.ApprovalStatus);
        Assert.Equal("Otomatik banka onayı", vm.ApprovalSourceLabel);
        Assert.Equal("Sistem", vm.ApprovedByLabel);
        Assert.Equal(At.LocalDateTime, vm.ApprovedAtLocal);
        Assert.Equal("Yayın devredilince bağlanacak", vm.ShipmentStatus);
        Assert.Equal("25,50 ₺ fark, bakiyeye yazılmadı", vm.ShipmentDifferenceText);
        Assert.Equal(new[] { "wrong-customer", "not-customer-payment", "bank-returned", "data-subject-objection", "other" },
            vm.Reasons.Select(reason => reason.Code));

        vm.SelectedReasonCode = "bank-returned";
        await vm.RevertAsync();

        Assert.Equal("Onay geri alındı", vm.ApprovalStatus);
        Assert.Equal("Havale onayı geri alındı. · Kargo kararı duruyor · Kargoya verilmiş · Alıcı ödemeli işaretini müşteri kartından kaldırın.",
            vm.ResultMessage);
        Assert.Equal(customerId, vm.RecipientPaysCustomerId);
    }

    [Theory]
    [InlineData("bank", false)]
    [InlineData("payment", true)]
    public async Task Tahsis_geri_alma_bankaysa_havale_yoluna_yonlendirir(string kind, bool posts)
    {
        var allocation = Allocation(kind);
        using var fixture = new Fixture(Row("approved") with { Requests = Requests(allocation) });
        fixture.ReverseReply = _ => Task.FromResult(new BankApiResult<AllocationReverseResultDto>(null, 409, "use-bank-revert"));
        var vm = fixture.ViewModel;
        vm.SelectedReasonCode = "other";

        Assert.Equal(posts, vm.CanReverseAllocation(allocation));
        await vm.ReverseAllocationAsync(allocation);
        await vm.ReverseAllocationAsync(allocation);

        Assert.Equal(posts ? 1 : 0, fixture.Reversals.Count);
        Assert.Equal(posts ? 1 : 0, fixture.Refreshes.Count);
        Assert.Contains("ilgili havalenin “Geri al” eylemini", vm.ResultMessage);
        Assert.Equal(vm.ResultMessage, vm.GetAllocationHint(allocation));
        Assert.False(vm.CanReverseAllocation(allocation));
        Assert.True(vm.CanRevert);
        Assert.Empty(fixture.Reverts);
    }

    [Theory]
    [InlineData("awaiting")]
    [InlineData("unmatched")]
    public async Task Acik_havalenin_ayrinti_GET_ile_gelen_tahsisi_tek_basina_geri_alinir(string decision)
    {
        var proposal = new BankCustomerRef(Guid.NewGuid().ToString("N"), null, null);
        var allocation = Allocation();
        using var fixture = new Fixture(Row(decision) with { Proposal = proposal });
        fixture.ReadDetails = Requests(allocation);
        var vm = fixture.ViewModel;

        Assert.False(vm.HasAllocations);
        await fixture.Detail.InitializeAsync();

        Assert.Equal(1, fixture.DetailReads);
        Assert.False(vm.IsApproved);
        Assert.False(vm.CanRevert);
        Assert.True(vm.HasAllocations);
        var provided = Assert.Single(vm.Allocations);
        Assert.Equal(allocation, provided);
        Assert.True(vm.CanReverseAllocation(provided));
        await vm.ReverseAllocationAsync(Allocation());
        await vm.ReverseAllocationAsync(provided with { Amount = provided.Amount + 1 });
        Assert.Empty(fixture.Reversals);

        await vm.ReverseAllocationAsync(provided);

        var call = Assert.Single(fixture.Reversals);
        Assert.Equal(fixture.OpenedScope, call.Scope);
        Assert.Equal(provided.Id, call.Id);
        Assert.True(call.Request.RequestId is { } key && key != Guid.Empty);
        Assert.Equal((null, "Tahsis geri alındı."), Assert.Single(fixture.Refreshes));
        Assert.Empty(fixture.Reverts);
    }

    [Theory]
    [InlineData("awaiting", false)]
    [InlineData("unmatched", true)]
    [InlineData("dismissed", false)]
    [InlineData("approved", false)]
    public async Task Onayda_tahsis_verilmediyse_veya_ayrinti_okunamazsa_yazim_yok(string decision, bool stopped)
    {
        var proposal = new BankCustomerRef(Guid.NewGuid().ToString("N"), null, null);
        var allocation = Allocation();
        var row = Row(decision) with { Proposal = proposal, Requests = decision == "approved" ? null : Requests(allocation) };
        using var fixture = new Fixture(row, enabled: false, stopped: stopped);
        var vm = fixture.ViewModel;

        await fixture.Detail.InitializeAsync();
        await vm.ReverseAllocationAsync(allocation);

        Assert.False(vm.HasAllocations);
        Assert.False(vm.CanReverseAllocation(allocation));
        Assert.Equal(0, fixture.DetailReads);
        Assert.Empty(fixture.Reversals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Onay_beklerken_sorular_kapanirsa_onceki_tahsis_yazilmaz(bool stopped)
    {
        var proposal = new BankCustomerRef(Guid.NewGuid().ToString("N"), null, null);
        var allocation = Allocation();
        using var fixture = new Fixture(Row("unmatched") with { Proposal = proposal });
        fixture.ReadDetails = Requests(allocation);
        await fixture.Detail.InitializeAsync();
        Assert.True(fixture.ViewModel.CanReverseAllocation(allocation));

        fixture.CurrentScope = fixture.OpenedScope with
        {
            Bank = fixture.OpenedScope.Bank! with { Enabled = false, Stopped = stopped }
        };
        await fixture.ViewModel.ReverseAllocationAsync(allocation);

        Assert.False(fixture.ViewModel.CanReverseAllocation(allocation));
        Assert.False(fixture.ViewModel.HasAllocations);
        Assert.Equal(1, fixture.DetailReads);
        Assert.Empty(fixture.Reversals);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    [InlineData(503)]
    public async Task Belirsiz_sonuc_okumayi_yeniler_ve_ayni_secimi_tekrar_gondermez(int status)
    {
        using var fixture = new Fixture(Row("approved"));
        fixture.RevertReply = _ => Task.FromResult(new BankApiResult<BankRevertResultDto>(null, status, null));
        var vm = fixture.ViewModel;
        vm.SelectedReasonCode = "other";

        await vm.RevertAsync();
        await vm.RevertAsync();

        Assert.Single(fixture.Reverts);
        Assert.Equal(Uncertain, vm.ResultMessage);
        Assert.Null(vm.RevertResult);
        Assert.Equal((null, Uncertain), Assert.Single(fixture.Refreshes));
        Assert.False(vm.CanRevert);
    }

    [Fact]
    public async Task Diger_geri_alma_eylemi_yazim_ve_liste_yenilemesi_bitene_kadar_baslamaz()
    {
        var allocation = Allocation();
        var reply = Pending<BankApiResult<BankRevertResultDto>>();
        var refreshStarted = Pending<bool>();
        var refreshDone = Pending<bool>();
        using var fixture = new Fixture(Row("approved") with { Requests = Requests(allocation) });
        fixture.RevertReply = _ => reply.Task;
        fixture.RefreshReply = () =>
        {
            refreshStarted.SetResult(true);
            return refreshDone.Task;
        };
        var vm = fixture.ViewModel;
        vm.SelectedReasonCode = "other";
        var flight = vm.RevertAsync();

        Assert.True(vm.IsBusy);
        await vm.RevertAsync();
        await vm.ReverseAllocationAsync(allocation);
        reply.SetResult(Ok(Reverted()));
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(vm.IsBusy);
        await vm.ReverseAllocationAsync(allocation);
        refreshDone.SetResult(true);
        await flight;

        Assert.False(vm.IsBusy);
        Assert.Single(fixture.Reverts);
        Assert.Empty(fixture.Reversals);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("auth")]
    [InlineData("selection")]
    public async Task Kapanan_veya_kapsami_degisen_cekmece_bekleyen_yazimi_iptal_eder(string change)
    {
        using var fixture = new Fixture(Row("approved"));
        var reply = Pending<BankApiResult<BankRevertResultDto>>();
        fixture.RevertReply = _ => reply.Task;
        var vm = fixture.ViewModel;
        vm.SelectedReasonCode = "other";
        var pending = vm.RevertAsync();
        var call = Assert.Single(fixture.Reverts);

        switch (change)
        {
            case "close": fixture.Detail.Dispose(); break;
            case "auth":
                fixture.CurrentScope = fixture.OpenedScope with { AuthGeneration = fixture.OpenedScope.AuthGeneration + 1 };
                vm.RefreshContext();
                break;
            case "selection":
                fixture.SelectionCurrent = false;
                vm.RefreshContext();
                break;
        }

        Assert.True(call.Token.IsCancellationRequested);
        reply.SetResult(Ok(Reverted()));
        await pending;

        Assert.False(vm.IsCurrent);
        Assert.False(vm.CanRevert);
        Assert.Null(vm.ResultMessage);
        Assert.Null(vm.RevertResult);
        Assert.Empty(fixture.Refreshes);
    }

    [Fact]
    public async Task Musteri_degisiminde_onceki_tahsis_yaniti_yeni_ayrintiya_gecmez()
    {
        var firstCustomer = new BankCustomerRef(Guid.NewGuid().ToString("N"), null, null);
        var secondCustomer = new BankCustomerRef(Guid.NewGuid().ToString("N"), null, null);
        var allocation = Allocation();
        using var fixture = new Fixture(Row("unmatched") with { Proposal = firstCustomer, ManualCustomer = secondCustomer });
        fixture.ReadDetails = Requests(allocation);
        await fixture.Detail.InitializeAsync();
        var reply = Pending<BankApiResult<AllocationReverseResultDto>>();
        fixture.ReverseReply = _ => reply.Task;
        var vm = fixture.ViewModel;
        var pending = vm.ReverseAllocationAsync(allocation);
        var call = Assert.Single(fixture.Reversals);

        fixture.ReadDetails = Requests();
        await fixture.Detail.SelectCustomerAsync(Guid.Parse(secondCustomer.Id));
        Assert.True(call.Token.IsCancellationRequested);
        reply.SetResult(Ok(new AllocationReverseResultDto(allocation.Id, At)));
        await pending;

        Assert.True(vm.IsCurrent);
        Assert.False(vm.HasAllocations);
        Assert.Null(vm.ResultMessage);
        Assert.Empty(fixture.Refreshes);
    }

    private static BankTransferItem Row(string decision) => new(Guid.NewGuid(), 17, decision, 60m, At,
        IbanMasked: null, Description: null, DescriptionPurged: false, Proposal: null, ManualCustomer: null,
        Layer: null, Candidates: [], AskReasons: [], Requests: null, DismissReason: null, DecidedAt: At,
        ApprovalSource: null, ApprovedBy: null, PaymentId: Guid.NewGuid(), Customer: null,
        TransactionDeleted: false, ShipmentState: null, ShipmentReason: null, ShipmentDifference: null);

    private static BankAllocationRowDto Allocation(string kind = "payment") => new(Guid.NewGuid(), Guid.NewGuid(), kind, 42m);
    private static BankRequestsDto Requests(params BankAllocationRowDto[] allocations) => new(false, [], [], allocations);
    private static BankRevertResultDto Reverted() => new("unmatched", 18, "rejected", false, false, false);
    private static BankApiResult<T> Ok<T>(T value) where T : class => new(value, 200, null);
    private static TaskCompletionSource<T> Pending<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record RevertCall(BankStateObservation Scope, Guid Id, BankRevertRequest Request, CancellationToken Token);
    private sealed record AllocationCall(BankStateObservation Scope, Guid Id, AllocationReverseRequest Request, CancellationToken Token);

    private sealed class Fixture : IDisposable
    {
        public Fixture(BankTransferItem row, bool enabled = true, bool stopped = false)
        {
            OpenedScope = new BankStateObservation(Guid.NewGuid(), Guid.NewGuid(), 4, Guid.NewGuid(),
                new BankCountDto(enabled, stopped, true, 0, 0, At, 0, 0, false, WpfScopeVerified: true), true, At,
                LicenseGeneration: 2);
            CurrentScope = OpenedScope;
            Detail = new BankTransferDecisionViewModel(row, OpenedScope, () => CurrentScope, () => SelectionCurrent,
                (_, _, _, _) =>
                {
                    DetailReads++;
                    return Task.FromResult(Ok(ReadDetails));
                }, (_, _, _) => throw new InvalidOperationException());
            ViewModel = new BankTransferRevertViewModel(OpenedScope, Detail, (scope, id, request, token) =>
            {
                var call = new RevertCall(scope, id, request, token);
                Reverts.Add(call);
                return RevertReply(call);
            }, (scope, id, request, token) =>
            {
                var call = new AllocationCall(scope, id, request, token);
                Reversals.Add(call);
                return ReverseReply(call);
            }, (removedId, message) =>
            {
                Refreshes.Add((removedId, message));
                return RefreshReply();
            });
        }

        public BankStateObservation OpenedScope { get; }
        public BankStateObservation CurrentScope { get; set; }
        public bool SelectionCurrent { get; set; } = true;
        public BankTransferDecisionViewModel Detail { get; }
        public BankTransferRevertViewModel ViewModel { get; }
        public int DetailReads { get; private set; }
        public BankRequestsDto ReadDetails { get; set; } = Requests();
        public List<RevertCall> Reverts { get; } = [];
        public List<AllocationCall> Reversals { get; } = [];
        public List<(Guid? RemovedId, string Message)> Refreshes { get; } = [];
        public Func<RevertCall, Task<BankApiResult<BankRevertResultDto>>> RevertReply { get; set; } = _ => Task.FromResult(Ok(Reverted()));
        public Func<AllocationCall, Task<BankApiResult<AllocationReverseResultDto>>> ReverseReply { get; set; } =
            call => Task.FromResult(Ok(new AllocationReverseResultDto(call.Id, At)));
        public Func<Task> RefreshReply { get; set; } = () => Task.CompletedTask;

        public void Dispose()
        {
            ViewModel.Dispose();
            Detail.Dispose();
        }
    }
}
