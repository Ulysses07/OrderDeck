using System.Net.Http;
using System.Text.Json;
using FluentAssertions;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.Tests.ViewModels;

public sealed class BankTransferDecisionViewModelTests
{
    [Fact]
    public async Task Gecerli_bos_istek_yaniti_dekontsuz_onaylanabilir()
    {
        var proposal = Customer();
        var fixture = new Fixture(Item() with { Proposal = proposal });
        using var vm = fixture.ViewModel;
        var key = Guid.NewGuid();

        vm.TryBuildConfirm(key, out _).Should().BeFalse();
        await vm.InitializeAsync();

        vm.CanConfirm.Should().BeTrue();
        vm.ConfirmLabel.Should().Be("Evet");
        var request = Build(vm, key).Request;
        request.PaymentRequests.Should().BeEmpty();
        request.ReceiptPaymentId.Should().BeNull();
        request.ReceiptStatus.Should().BeNull();
        fixture.Reads.Should().ContainSingle().Which.CustomerId.Should().Be(Guid.Parse(proposal.Id));
    }

    [Fact]
    public async Task Geciken_musteri_istegi_son_secimin_verisini_ezmez()
    {
        var first = Customer();
        var second = Customer();
        var row = Item() with { Candidates = [first, second] };
        var fixture = new Fixture(row);
        using var vm = fixture.ViewModel;
        var firstReply = Pending<BankRequestsDto>();
        var secondReply = Pending<BankRequestsDto>();
        var firstRequest = Request();
        var secondRequest = Request();
        var receipt = Receipt("pending");
        fixture.ReadDetails = read => read.CustomerId == Guid.Parse(first.Id) ? firstReply.Task : secondReply.Task;

        var oldTask = vm.SelectCustomerAsync(Guid.Parse(first.Id));
        var newTask = vm.SelectCustomerAsync(Guid.Parse(second.Id));
        fixture.Reads[0].Token.IsCancellationRequested.Should().BeTrue();
        fixture.Reads[1].Scope.Should().Be(fixture.OpenedScope);
        fixture.Reads[1].TransactionId.Should().Be(row.Id);
        vm.TryBuildConfirm(Guid.NewGuid(), out _).Should().BeFalse();

        secondReply.SetResult(Ok(Details([secondRequest], [receipt])));
        await newTask;
        vm.SelectedReceipt = receipt;
        firstReply.SetResult(Ok(Details([firstRequest])));
        await oldTask;

        vm.Requests.Should().ContainSingle().Which.Row.Should().Be(secondRequest);
        vm.SelectedReceipt.Should().Be(receipt);
        var request = Build(vm).Request;
        request.WpfCustomerId.Should().Be(second.Id);
        request.PaymentRequests.Should().Equal(new BankConfirmRequestRow(secondRequest.RecordId, secondRequest.Version));
    }

    [Fact]
    public async Task Aramanin_son_yaniti_kullanilir_ve_istek_okumasini_iptal_etmez()
    {
        var proposal = Customer();
        var fixture = new Fixture(Item() with { Proposal = proposal });
        using var vm = fixture.ViewModel;
        var requests = Pending<BankRequestsDto>();
        var oldSearch = Pending<IReadOnlyList<BankCustomerHitDto>>();
        var newSearch = Pending<IReadOnlyList<BankCustomerHitDto>>();
        fixture.ReadDetails = _ => requests.Task;
        fixture.ReadSearch = read => read.Query == "ilk" ? oldSearch.Task : newSearch.Task;
        var reading = vm.InitializeAsync();

        vm.SearchText = "ilk";
        var first = vm.SearchCustomersAsync();
        vm.SearchText = " son ";
        var second = vm.SearchCustomersAsync();
        fixture.Searches[0].Token.IsCancellationRequested.Should().BeTrue();
        fixture.Searches[1].Scope.Should().Be(fixture.OpenedScope);
        fixture.Searches[1].Query.Should().Be("son");
        fixture.Reads[0].Token.IsCancellationRequested.Should().BeFalse();

        var hit = new BankCustomerHitDto(Guid.NewGuid().ToString("N"), "sentetik-aday", "Örnek Aday", "TikTok");
        newSearch.SetResult(Ok<IReadOnlyList<BankCustomerHitDto>>([hit]));
        await second;
        oldSearch.SetResult(Ok<IReadOnlyList<BankCustomerHitDto>>([]));
        await first;
        requests.SetResult(Ok(Details()));
        await reading;

        vm.SearchResults.Should().ContainSingle().Which.Display.Should().Be("sentetik-aday · Örnek Aday · TikTok");
        vm.CanConfirm.Should().BeTrue();

        // Callback kaydın yerelde bulunmadığı durumu temsil ediyor.
        await vm.SelectCustomerAsync(Guid.Parse(hit.Id));
        vm.OpenLocalCustomer();
        fixture.OpenedCustomers.Should().ContainSingle().Which.Should().Be(Guid.Parse(hit.Id));
        Build(vm).Request.WpfCustomerId.Should().Be(hit.Id);
    }

    [Fact]
    public async Task Yeni_secim_onceki_istekleri_dekontu_ve_bekleyen_aramayi_temizler()
    {
        var proposal = Customer();
        var second = Customer();
        var receipt = Receipt("pending");
        var fixture = new Fixture(Item() with
        {
            Proposal = proposal,
            Candidates = [second],
            Requests = Details([Request()], [receipt])
        });
        using var vm = fixture.ViewModel;
        await vm.InitializeAsync();
        vm.SelectedReceipt = receipt;
        var searchReply = Pending<IReadOnlyList<BankCustomerHitDto>>();
        var detailReply = Pending<BankRequestsDto>();
        fixture.ReadDetails = _ => detailReply.Task;
        fixture.ReadSearch = _ => searchReply.Task;
        vm.SearchText = "aday";
        var searching = vm.SearchCustomersAsync();

        var selecting = vm.SelectCustomerAsync(Guid.Parse(second.Id));
        vm.Requests.Should().BeEmpty();
        vm.Receipts.Should().BeEmpty();
        vm.SelectedReceipt.Should().BeNull();
        vm.CanConfirm.Should().BeFalse();
        fixture.Searches[0].Token.IsCancellationRequested.Should().BeTrue();
        searchReply.SetResult(Ok<IReadOnlyList<BankCustomerHitDto>>([
            new(Guid.NewGuid().ToString("N"), "sentetik-sonuç", null, "TikTok")
        ]));
        detailReply.SetResult(Ok(Details()));
        await Task.WhenAll(selecting, searching);

        vm.SearchResults.Should().BeEmpty();
        vm.CanConfirm.Should().BeTrue();
    }

    [Fact]
    public async Task Varsayilan_secim_ve_surumu_dondurulur_listede_verilen_tahsis_korunur()
    {
        var first = Request(version: 0) with { State = "unconfirmed", Unreliable = true, Expired = true };
        var second = Request(version: 12) with { Selected = false, PaidLooking = true, OverpaidLooking = true };
        var allocation = new BankAllocationRowDto(Guid.NewGuid(), first.RecordId, "payment", 20m);
        var sourceRows = new List<BankRequestRowDto> { first, second };
        var original = Item() with
        {
            Proposal = Customer(),
            Requests = Details(sourceRows, allocations: [allocation])
        };
        var fixture = new Fixture(original);
        using var vm = fixture.ViewModel;
        sourceRows.Clear();
        await vm.InitializeAsync();

        fixture.Reads.Should().BeEmpty();
        vm.Allocations.Should().Equal(allocation);
        vm.Requests.Select(choice => choice.Row).Should().Equal(first, second);
        vm.Requests.Select(choice => choice.IsSelected).Should().Equal(true, false);
        vm.Requests[0].Warnings.Should().Be("Güvenilmez · Süresi geçmiş");
        vm.Requests[1].Warnings.Should().Be("Ödenmiş görünüyor · Fazla ödenmiş görünüyor");
        var key = Guid.NewGuid();
        var intent = Build(vm, key);
        vm.Requests[0].IsSelected = false;
        vm.Requests[1].IsSelected = true;
        intent.Request.PaymentRequests.Should().Equal(new BankConfirmRequestRow(first.RecordId, 0));
        Build(vm).Request.PaymentRequests.Should().Equal(new BankConfirmRequestRow(second.RecordId, 12));
        intent.Request.RequestId.Should().Be(key);
        intent.Request.DecisionRevision.Should().Be(original.DecisionRevision);
        intent.TransactionId.Should().Be(original.Id);
        intent.LicenseId.Should().Be(fixture.OpenedScope.LicenseId);

        fixture.ReadDetails = _ => Task.FromResult(Ok(Details(allocations: [allocation])));
        await vm.SelectCustomerAsync(Guid.Parse(original.Proposal!.Id));
        vm.Allocations.Should().Equal(allocation);
        vm.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, "Evet", true)]
    [InlineData("pending", "Bu dekontu onayla", true)]
    [InlineData("approved", "Bu dekontun havalesi", false)]
    public async Task Dekont_kolu_yalniz_kendi_jetonlarini_ve_dogru_istekleri_tasir(
        string? status, string label, bool includesRequests)
    {
        var row = Request();
        var receipt = status is null ? null : Receipt(status);
        using var vm = new Fixture(Item() with
        {
            Proposal = Customer(),
            Requests = Details([row], receipt is null ? [] : [receipt])
        }).ViewModel;
        await vm.InitializeAsync();
        vm.SelectedReceipt = receipt;

        vm.ConfirmLabel.Should().Be(label);
        vm.Requests.Should().ContainSingle().Which.IsSelected.Should().BeTrue();
        var request = Build(vm).Request;
        request.ReceiptPaymentId.Should().Be(receipt?.PaymentId);
        request.ReceiptStatus.Should().Be(status);
        request.PaymentRequests.Should().HaveCount(includesRequests ? 1 : 0);
        if (includesRequests)
            request.PaymentRequests.Should().Equal(new BankConfirmRequestRow(row.RecordId, row.Version));
        var json = JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        json.Should().NotContain("shownOverpayment").And.NotContain("shownRemaining")
            .And.NotContain("orderIds").And.NotContain("shipmentDirective");
    }

    [Theory]
    [InlineData("in-progress")]
    [InlineData("bad-version")]
    [InlineData("unknown-state")]
    [InlineData("unknown-receipt")]
    [InlineData("duplicate-id")]
    [InlineData("missing-response")]
    public async Task Guvenli_olmayan_istek_cevabi_onaya_kapali(string scenario)
    {
        var fixture = new Fixture(Item() with { Proposal = Customer() });
        using var vm = fixture.ViewModel;
        var row = Request();
        var details = scenario switch
        {
            "in-progress" => Details([row], [Receipt("approved")]) with { RequestInProgress = true },
            "bad-version" => Details([row with { Version = -1 }]),
            "unknown-state" => Details([row with { State = "unknown" }]),
            "unknown-receipt" => Details([row], [Receipt("unknown")]),
            "duplicate-id" => Details([row, row with { Version = row.Version + 1 }]),
            _ => null
        };
        fixture.ReadDetails = _ => Task.FromResult(new BankApiResult<BankRequestsDto>(details, 200, null));
        await vm.InitializeAsync();
        vm.SelectedReceipt = vm.Receipts.FirstOrDefault();

        vm.CanConfirm.Should().BeFalse();
        vm.TryBuildConfirm(Guid.NewGuid(), out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("account")]
    [InlineData("session")]
    [InlineData("license")]
    [InlineData("license-generation")]
    [InlineData("replica")]
    [InlineData("unverified")]
    [InlineData("stopped")]
    [InlineData("selection")]
    [InlineData("drawer")]
    public async Task Kapsam_veya_cekmecenin_omru_degistikten_sonra_gec_iki_cevap_yok_sayilir(string change)
    {
        var fixture = new Fixture(Item() with { Proposal = Customer() });
        using var vm = fixture.ViewModel;
        var detailReply = Pending<BankRequestsDto>();
        var searchReply = Pending<IReadOnlyList<BankCustomerHitDto>>();
        fixture.ReadDetails = _ => detailReply.Task;
        fixture.ReadSearch = _ => searchReply.Task;
        var detail = vm.InitializeAsync();
        vm.SearchText = "aday";
        var search = vm.SearchCustomersAsync();
        var scope = fixture.OpenedScope;

        fixture.CurrentScope = change switch
        {
            "account" => scope with { AccountId = Guid.NewGuid() },
            "session" => scope with { AuthGeneration = scope.AuthGeneration + 1 },
            "license" => scope with { LicenseId = Guid.NewGuid() },
            "license-generation" => scope with { LicenseGeneration = scope.LicenseGeneration + 1 },
            "replica" => scope with { ReplicaId = Guid.NewGuid() },
            "unverified" => scope with { Bank = scope.Bank! with { WpfScopeVerified = false } },
            "stopped" => scope with { Bank = scope.Bank! with { Stopped = true } },
            _ => scope
        };
        if (change == "selection") fixture.SelectionIsCurrent = false;
        if (change == "drawer") vm.Dispose();
        else vm.RefreshContext();

        fixture.Reads[0].Token.IsCancellationRequested.Should().BeTrue();
        fixture.Searches[0].Token.IsCancellationRequested.Should().BeTrue();
        detailReply.SetResult(Ok(Details([Request()])));
        searchReply.SetResult(Ok<IReadOnlyList<BankCustomerHitDto>>([
            new(Guid.NewGuid().ToString("N"), "sentetik-sonuç", null, "TikTok")
        ]));
        await Task.WhenAll(detail, search);

        vm.IsCurrent.Should().BeFalse();
        vm.Requests.Should().BeEmpty();
        vm.SearchResults.Should().BeEmpty();
        vm.TryBuildConfirm(Guid.NewGuid(), out _).Should().BeFalse();
        vm.OpenLocalCustomer();
        fixture.OpenedCustomers.Should().BeEmpty();
    }

    [Fact]
    public async Task Guncel_gozlem_veya_secim_degisimini_bildirim_olmadan_da_onay_kapisi_gorur()
    {
        var fixture = new Fixture(Item() with { Proposal = Customer(), Requests = Details() });
        using var vm = fixture.ViewModel;
        await vm.InitializeAsync();
        var scope = fixture.OpenedScope;
        fixture.CurrentScope = scope with { ObservedAt = scope.ObservedAt.AddSeconds(30), Bank = scope.Bank! with { Awaiting = 3 } };
        vm.TryBuildConfirm(Guid.Empty, out _).Should().BeFalse();
        vm.TryBuildConfirm(Guid.NewGuid(), out _).Should().BeTrue();

        fixture.CurrentScope = scope with { AuthGeneration = scope.AuthGeneration + 1 };
        vm.TryBuildConfirm(Guid.NewGuid(), out _).Should().BeFalse();
        await vm.SearchCustomersAsync();
        fixture.Searches.Should().BeEmpty();
    }

    [Fact]
    public async Task Gecersiz_kapsam_yerel_ve_uzak_okuma_yapamaz()
    {
        var scope = Scope();
        var fixture = new Fixture(Item() with { Proposal = Customer(), Requests = Details() },
            scope with { Bank = scope.Bank! with { WpfScopeVerified = false } });
        using var vm = fixture.ViewModel;
        fixture.CurrentScope = scope;
        vm.SearchText = "aday";
        await vm.InitializeAsync();
        await vm.SearchCustomersAsync();

        vm.IsCurrent.Should().BeFalse();
        vm.CanConfirm.Should().BeFalse();
        fixture.Reads.Should().BeEmpty();
        fixture.Searches.Should().BeEmpty();
    }

    [Fact]
    public async Task Aciklamasi_temizlenmis_ve_banka_hareketi_silinmis_satirlarin_alanlari_farklidir()
    {
        var reasons = new List<BankAskReasonDto> { new("sample", "Örnek neden") };
        var original = Item() with
        {
            Proposal = Customer(),
            DescriptionPurged = true,
            AskReasons = reasons,
            Requests = Details([Request()], [Receipt("pending")])
        };
        using var vm = new Fixture(original).ViewModel;
        using var deleted = new Fixture(original with
        {
            TransactionDeleted = true,
            Customer = Customer(),
            PaymentId = Guid.NewGuid()
        }).ViewModel;
        reasons.Clear();
        await deleted.InitializeAsync();

        vm.TransactionNotice.Should().Be("Açıklama saklama süresi doldu");
        vm.OpenedItem.Description.Should().BeNull();
        vm.OpenedItem.IbanMasked.Should().Be(original.IbanMasked);
        vm.OpenedItem.AskReasons.Should().ContainSingle().Which.Text.Should().Be("Örnek neden");
        vm.Proposal!.Platform.Should().Be("TikTok");

        deleted.TransactionNotice.Should().Be("Banka hareketi silindi");
        deleted.OpenedItem.Amount.Should().Be(original.Amount);
        deleted.OpenedItem.OccurredAt.Should().Be(original.OccurredAt);
        deleted.PaymentCustomer.Should().NotBeNull();
        deleted.OpenedItem.IbanMasked.Should().BeNull();
        deleted.OpenedItem.Description.Should().BeNull();
        deleted.OpenedItem.AskReasons.Should().BeEmpty();
        deleted.OpenedItem.DecisionRevision.Should().BeNull();
        deleted.Proposal.Should().BeNull();
        deleted.Receipts.Should().BeEmpty();
        deleted.CanConfirm.Should().BeFalse();
    }

    [Fact]
    public async Task Elle_eslenen_musteri_oneriden_ayridir_ve_eslesmeyen_satir_get_ile_okunur()
    {
        var proposal = Customer();
        var manual = Customer();
        var fixture = new Fixture(Item() with
        {
            Decision = "unmatched",
            Proposal = proposal,
            ManualCustomer = manual,
            Requests = Details([Request()])
        });
        using var vm = fixture.ViewModel;
        await vm.InitializeAsync();

        vm.SelectedCustomer!.Id.Should().Be(Guid.Parse(proposal.Id));
        vm.ManualCustomer!.Id.Should().Be(Guid.Parse(manual.Id));
        fixture.Reads.Should().ContainSingle().Which.CustomerId.Should().Be(Guid.Parse(proposal.Id));
        await vm.SelectCustomerAsync(Guid.Parse(manual.Id));
        vm.Proposal!.Id.Should().Be(Guid.Parse(proposal.Id));
        Build(vm).Request.WpfCustomerId.Should().Be(manual.Id);
    }

    [Fact]
    public async Task Arama_hatasi_sorguyu_ve_sunucunun_hata_metnini_gostermez()
    {
        var fixture = new Fixture(Item());
        using var vm = fixture.ViewModel;
        vm.SearchText = "@a";
        await vm.SearchCustomersAsync();
        fixture.Searches.Should().BeEmpty();

        vm.SearchText = "örnek sorgu";
        fixture.ReadSearch = _ => Task.FromException<BankApiResult<IReadOnlyList<BankCustomerHitDto>>>(
            new HttpRequestException(vm.SearchText));
        await vm.SearchCustomersAsync();
        vm.SearchNotice.Should().Be("Müşteri araması tamamlanamadı.");
        vm.SearchResults.Should().BeEmpty();
    }

    private sealed record Read(BankStateObservation Scope, Guid TransactionId, Guid CustomerId, CancellationToken Token);
    private sealed record Search(BankStateObservation Scope, string Query, CancellationToken Token);

    private sealed class Fixture
    {
        public Fixture(BankTransferItem item, BankStateObservation? scope = null)
        {
            OpenedScope = scope ?? Scope();
            CurrentScope = OpenedScope;
            ViewModel = new BankTransferDecisionViewModel(item, OpenedScope, () => CurrentScope, () => SelectionIsCurrent,
                (expected, transactionId, customerId, token) =>
                {
                    var read = new Read(expected, transactionId, customerId, token);
                    Reads.Add(read);
                    return ReadDetails(read);
                },
                (expected, query, token) =>
                {
                    var read = new Search(expected, query, token);
                    Searches.Add(read);
                    return ReadSearch(read);
                }, OpenedCustomers.Add);
        }

        public BankTransferDecisionViewModel ViewModel { get; }
        public BankStateObservation OpenedScope { get; }
        public BankStateObservation? CurrentScope { get; set; }
        public bool SelectionIsCurrent { get; set; } = true;
        public List<Read> Reads { get; } = [];
        public List<Search> Searches { get; } = [];
        public List<Guid> OpenedCustomers { get; } = [];
        public Func<Read, Task<BankApiResult<BankRequestsDto>>> ReadDetails { get; set; } = _ => Task.FromResult(Ok(Details()));
        public Func<Search, Task<BankApiResult<IReadOnlyList<BankCustomerHitDto>>>> ReadSearch { get; set; } =
            _ => Task.FromResult(Ok<IReadOnlyList<BankCustomerHitDto>>([]));
    }

    private static BankTransferDecisionViewModel.ConfirmIntent Build(BankTransferDecisionViewModel viewModel, Guid? key = null)
    {
        viewModel.TryBuildConfirm(key ?? Guid.NewGuid(), out var intent).Should().BeTrue();
        return intent!;
    }

    private static TaskCompletionSource<BankApiResult<T>> Pending<T>() where T : class =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static BankApiResult<T> Ok<T>(T value) where T : class => new(value, 200, null);

    private static readonly DateTimeOffset At = new(2026, 6, 1, 10, 15, 0, TimeSpan.Zero);

    private static BankStateObservation Scope() => new(Guid.NewGuid(), Guid.NewGuid(), 4, Guid.NewGuid(),
        new BankCountDto(true, false, true, 1, 0, At, 0, 0, false, WpfScopeVerified: true), true, At, LicenseGeneration: 2);

    private static BankTransferItem Item() => new(Guid.NewGuid(), 17, "awaiting", 60m, At,
        IbanMasked: "TR••••", Description: "Maskeli açıklama", DescriptionPurged: false,
        Proposal: null, ManualCustomer: null, Layer: null, Candidates: [], AskReasons: [], Requests: null,
        DismissReason: null, DecidedAt: null, ApprovalSource: null, ApprovedBy: null, PaymentId: null, Customer: null,
        TransactionDeleted: false, ShipmentState: null, ShipmentReason: null, ShipmentDifference: null);

    private static BankCustomerRef Customer() => new(Guid.NewGuid().ToString("N"), "sentetik-aday", "TikTok");

    private static BankRequestRowDto Request(int version = 8) => new(Guid.NewGuid(), version, $"session:{Guid.NewGuid():N}",
        "delivered", 80m, 75m, 60m, At, At, Unreliable: false, Expired: false, PaidLooking: false, OverpaidLooking: false,
        Selected: true);

    private static BankReceiptDto Receipt(string status) => new(Guid.NewGuid(), status, 60m, At, null);

    private static BankRequestsDto Details(IReadOnlyList<BankRequestRowDto>? rows = null,
        IReadOnlyList<BankReceiptDto>? receipts = null, IReadOnlyList<BankAllocationRowDto>? allocations = null) =>
        new(false, rows ?? [], receipts ?? [], allocations ?? []);
}
