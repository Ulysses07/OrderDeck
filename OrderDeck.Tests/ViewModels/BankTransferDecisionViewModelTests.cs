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
        fixture.ReadDetails = _ => Task.FromResult(Ok(vm.OpenedItem.Requests!));
        await vm.InitializeAsync();
        vm.SelectedReceipt = receipt;
        Assert.Equal(receipt, vm.SelectedReceipt);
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

        Assert.Equal(Guid.Parse(original.Proposal!.Id), Assert.Single(fixture.Reads).CustomerId);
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnayliDekont_OnerisizVeFarkliMusteride_GercekHedefiKullanir(bool hasProposal)
    {
        var customer = Customer() with { Username = "sentetik-dekont", Platform = "Instagram" };
        var receipt = Receipt("approved") with { Customer = customer };
        var fixture = new Fixture(Item() with
        {
            Proposal = hasProposal ? Customer() : null,
            Requests = Details([Request()], [receipt])
        });
        using var vm = fixture.ViewModel;
        fixture.ReadDetails = _ => Task.FromResult(Ok(vm.OpenedItem.Requests!));
        await vm.InitializeAsync();
        Assert.Equal(hasProposal ? 1 : 0, fixture.Reads.Count);
        var pending = Pending<BankRequestsDto>();
        fixture.ReadDetails = _ => pending.Task;
        var selecting = vm.SelectReceiptAsync(receipt);
        Assert.Equal(hasProposal ? 2 : 1, fixture.Reads.Count);
        Assert.Equal(Guid.Parse(customer.Id), fixture.Reads[^1].CustomerId);
        Assert.False(vm.CanConfirm);
        Assert.Empty(vm.Requests);
        pending.SetResult(Ok(Details([Request()], [receipt])));
        await selecting;

        Assert.Equal("sentetik-dekont · Instagram", vm.SelectedCustomer!.Display);
        vm.OpenLocalCustomer();
        Assert.Equal(Guid.Parse(customer.Id), Assert.Single(fixture.OpenedCustomers));
        Assert.Equal("Bu dekontun havalesi", vm.ConfirmLabel);
        Assert.False(vm.CanSelectRequests);
        BankConfirmRequest? sent = null;
        using var actions = new BankTransferDecisionActions(vm, () => true, (_, _, body, _) =>
        {
            sent = Assert.IsType<BankConfirmRequest>(body);
            return Task.FromResult(Ok(new BankDecisionResultDto("closedbyreceipt", 18)));
        }, (_, _) => Task.CompletedTask);
        await actions.ConfirmAsync();

        var request = Assert.IsType<BankConfirmRequest>(sent);
        Assert.Equal(customer.Id, request.WpfCustomerId);
        Assert.Equal(receipt.PaymentId, request.ReceiptPaymentId);
        Assert.Equal("approved", request.ReceiptStatus);
        Assert.Empty(request.PaymentRequests!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DekontSecimiKalkinca_DuzEvet_DekontunMusterisineKaymaz(bool hasProposal)
    {
        var receipt = Receipt("approved") with { Customer = Customer() };
        var proposal = hasProposal ? Customer() : null;
        var details = Details(receipts: [receipt]);
        var fixture = new Fixture(Item() with { Proposal = proposal, Requests = details });
        fixture.ReadDetails = _ => Task.FromResult(Ok(details));
        using var vm = fixture.ViewModel;
        await vm.InitializeAsync();
        await vm.SelectReceiptAsync(receipt);
        Assert.True(vm.CanConfirm);

        await vm.SelectReceiptAsync(null);

        Assert.Null(vm.SelectedReceipt);
        Assert.Contains("iki ayrı ödeme", vm.ReceiptNotice);
        if (proposal is null)
        {
            Assert.Null(vm.SelectedCustomer);
            Assert.False(vm.CanConfirm);
        }
        else
        {
            Assert.Equal(proposal.Id, Build(vm).Request.WpfCustomerId);
            Assert.Equal(Guid.Parse(proposal.Id), fixture.Reads[^1].CustomerId);
        }
    }

    [Theory]
    [InlineData("kayıp")]
    [InlineData("durum")]
    [InlineData("müşteri")]
    public async Task OnerisizHavale_SecimKalkinca_GecersizDekontOnizlemeyeDonmez(string change)
    {
        var receipt = Receipt("approved") with { Customer = Customer() };
        var other = Receipt("pending");
        var details = Details(receipts: [receipt, other]);
        var fixture = new Fixture(Item() with { Requests = details });
        fixture.ReadDetails = _ => Task.FromResult(Ok(details));
        using var vm = fixture.ViewModel;
        await vm.InitializeAsync();
        await vm.SelectReceiptAsync(receipt);
        Assert.Equal(receipt, vm.SelectedReceipt);
        Assert.True(vm.CanConfirm);

        details = change switch
        {
            "kayıp" => Details(receipts: [other]),
            "durum" => Details(receipts: [receipt with { Status = "pending" }, other]),
            "müşteri" => Details(receipts: [receipt with { Customer = Customer() }, other]),
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };
        vm.OnPageRead(new([vm.OpenedItem], null), fixture.OpenedScope.Bank!);
        Assert.Equal(2, fixture.Reads.Count);
        Assert.Contains("Dekont bilgisi değişti", vm.RequestNotice);
        Assert.False(vm.CanConfirm);

        await vm.SelectReceiptAsync(null);

        Assert.Null(vm.SelectedCustomer);
        Assert.Null(vm.SelectedReceipt);
        Assert.Equal(other, Assert.Single(vm.Receipts));
        Assert.Null(vm.ReceiptNotice);
        Assert.False(vm.CanConfirm);
    }

    [Theory]
    [InlineData("approved", "yok")]
    [InlineData("pending", "yok")]
    [InlineData("approved", "öneri")]
    [InlineData("pending", "öneri")]
    [InlineData("approved", "seçim")]
    [InlineData("pending", "seçim")]
    public async Task DekontlarArasindaGecis_GeciciMusteriyiDuzEveteTasimaz(string status, string origin)
    {
        var known = Receipt("approved") with { Customer = Customer() };
        var unknown = Receipt(status);
        var proposal = origin == "yok" ? null : Customer();
        var picked = Customer();
        var details = Details(receipts: [known, unknown]);
        var fixture = new Fixture(Item() with
        {
            Proposal = proposal, Candidates = [picked], Requests = Details(receipts: [known])
        });
        fixture.ReadDetails = _ => Task.FromResult(Ok(details));
        using var vm = fixture.ViewModel;
        await vm.InitializeAsync();
        if (origin == "seçim") await vm.SelectCustomerAsync(Guid.Parse(picked.Id));
        await vm.SelectReceiptAsync(known);
        Assert.Equal(known.Customer!.Id, Build(vm).Request.WpfCustomerId);

        await vm.SelectReceiptAsync(unknown);
        Assert.Equal(unknown, vm.SelectedReceipt);
        var expected = origin == "seçim" ? picked : proposal;
        Assert.Equal(expected?.Id, vm.SelectedCustomer?.Id.ToString("N"));
        if (expected is null || status == "approved" && origin != "seçim")
            Assert.False(vm.CanConfirm);
        if (expected is not null)
            Assert.Equal(Guid.Parse(expected.Id), fixture.Reads[^1].CustomerId);

        await vm.SelectReceiptAsync(null);
        Assert.Null(vm.SelectedReceipt);
        if (expected is null)
        {
            Assert.Null(vm.SelectedCustomer);
            Assert.False(vm.TryBuildConfirm(Guid.NewGuid(), out _));
        }
        else
        {
            var request = Build(vm).Request;
            Assert.Equal(expected.Id, request.WpfCustomerId);
            Assert.Null(request.ReceiptPaymentId);
        }
    }

    [Theory]
    [InlineData("kimlik")]
    [InlineData("durum")]
    [InlineData("müşteri")]
    [InlineData("kira")]
    public async Task OnayliDekont_GuncelAdayVeyaKiraUymuyorsa_KararGondermez(string change)
    {
        var receipt = Receipt("approved") with { Customer = Customer() };
        var fixture = new Fixture(Item() with { Requests = Details(receipts: [receipt]) });
        using var vm = fixture.ViewModel;
        await vm.InitializeAsync();
        var current = change switch
        {
            "kimlik" => receipt with { PaymentId = Guid.NewGuid() },
            "durum" => receipt with { Status = "pending" },
            "müşteri" => receipt with { Customer = Customer() },
            _ => receipt
        };
        fixture.ReadDetails = _ => Task.FromResult(Ok(Details(receipts: [current]) with
        {
            RequestInProgress = change == "kira"
        }));
        await vm.SelectReceiptAsync(receipt);

        Assert.Single(fixture.Reads);
        Assert.False(vm.TryBuildConfirm(Guid.NewGuid(), out _));
        Assert.NotNull(vm.RequestNotice);
    }

    [Fact]
    public async Task OnayliDekont_MusteriBilinmiyorsa_SecicidenSonraAyniDekontuDogrular()
    {
        var receipt = Receipt("approved");
        var customer = Customer();
        var details = Details(receipts: [receipt]);
        var fixture = new Fixture(Item() with { Candidates = [customer], Requests = details });
        using var vm = fixture.ViewModel;
        fixture.ReadDetails = _ => Task.FromResult(Ok(details));
        await vm.InitializeAsync();
        vm.SelectedReceipt = receipt;
        Assert.False(vm.CanConfirm);
        Assert.Empty(fixture.Reads);

        await vm.SelectCustomerAsync(Guid.Parse(customer.Id));
        var request = Build(vm).Request;
        Assert.Equal(customer.Id, request.WpfCustomerId);
        Assert.Equal(receipt.PaymentId, request.ReceiptPaymentId);
        Assert.Empty(request.PaymentRequests!);
    }

    [Fact]
    public async Task OneriliHavale_AcilistaDekontuVeKirayi_YalnizMusteriAyrintisindanAlir()
    {
        var proposal = Customer();
        var stale = Receipt("pending");
        var approved = stale with { Status = "approved", Customer = proposal };
        var fixture = new Fixture(Item() with { Proposal = proposal, Requests = Details(receipts: [stale]) });
        using var vm = fixture.ViewModel;
        var current = Pending<BankRequestsDto>();
        fixture.ReadDetails = _ => current.Task;

        var opening = vm.InitializeAsync();
        Assert.Equal(Guid.Parse(proposal.Id), Assert.Single(fixture.Reads).CustomerId);
        Assert.Empty(vm.Receipts);
        Assert.False(vm.CanConfirm);
        current.SetResult(Ok(Details(receipts: [approved]) with { RequestInProgress = true }));
        await opening;

        Assert.Equal(approved, Assert.Single(vm.Receipts));
        Assert.Contains("iki ayrı ödeme", vm.ReceiptNotice);
        Assert.True(vm.RequestInProgress);
        Assert.False(vm.TryBuildConfirm(Guid.NewGuid(), out _));
    }

    [Fact]
    public async Task OnayliDekontAdayi_DuzEvet_AyriOdemeUyarisiGosterir()
    {
        var proposal = Customer();
        var receipt = Receipt("approved") with { Customer = proposal };
        var other = Customer();
        var fixture = new Fixture(Item() with
        {
            Proposal = proposal, Candidates = [other], Requests = Details(receipts: [Receipt("pending")])
        });
        using var vm = fixture.ViewModel;
        fixture.ReadDetails = _ => Task.FromResult(Ok(vm.OpenedItem.Requests!));
        await vm.InitializeAsync();
        Assert.Equal("pending", Assert.Single(vm.Receipts).Status);
        Assert.Null(vm.ReceiptNotice);
        var details = Details(receipts: [receipt]);
        fixture.ReadDetails = _ => Task.FromResult(Ok(details));
        await vm.SelectCustomerAsync(Guid.Parse(proposal.Id));
        Assert.Contains("iki ayrı ödeme", vm.ReceiptNotice);
        Assert.Contains("Bu dekontun havalesi", vm.ReceiptNotice);
        Assert.Null(Build(vm).Request.ReceiptPaymentId);

        await vm.SelectReceiptAsync(receipt);
        Assert.Null(vm.ReceiptNotice);
        vm.SelectedReceipt = null;
        Assert.Contains("iki ayrı ödeme", vm.ReceiptNotice);
        Assert.True(vm.CanConfirm);
        fixture.ReadDetails = _ => Task.FromResult(Ok(Details()));
        await vm.SelectCustomerAsync(Guid.Parse(other.Id));
        Assert.Null(vm.ReceiptNotice);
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
        var proposal = Customer();
        var details = Details([row], receipt is null ? [] : [receipt]);
        var fixture = new Fixture(Item() with { Proposal = proposal, Requests = details });
        fixture.ReadDetails = _ => Task.FromResult(Ok(details));
        using var vm = fixture.ViewModel;
        await vm.InitializeAsync();
        vm.SelectedReceipt = receipt;
        if (status == "approved")
        {
            // Müşterisi bilinmeyen dekontta otomatik öneri tek başına yeterli değil.
            Assert.False(vm.CanConfirm);
            await vm.SelectCustomerAsync(Guid.Parse(proposal.Id));
        }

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

    [Theory]
    [InlineData(false, "wpf-customer-purged", "Müşteri silinmiş; başka müşteri seçin")]
    [InlineData(false, "matching-stopped", "Banka bağlantısı durduruldu")]
    [InlineData(true, "matching-stopped", "Banka bağlantısı durduruldu")]
    [InlineData(false, "questions-off", "Havale soruları kapalı")]
    [InlineData(true, "questions-off", "Havale soruları kapalı")]
    public async Task MusteriOkumalari_409NedenleriniKorur(bool search, string code, string message)
    {
        var other = Customer();
        var fixture = new Fixture(Item() with { Proposal = Customer(), Candidates = [other], Requests = Details() });
        using var vm = fixture.ViewModel;
        await vm.InitializeAsync();
        var refreshes = 0;
        vm.RefreshBankStateAsync = () => { refreshes++; return Task.CompletedTask; };
        using var actions = new BankTransferDecisionActions(vm, () => true,
            (_, _, _, _) => throw new InvalidOperationException(), (_, _) => Task.CompletedTask);
        Assert.True(actions.CanConfirm);
        if (search)
        {
            fixture.ReadSearch = _ => Task.FromResult(new BankApiResult<IReadOnlyList<BankCustomerHitDto>>(null, 409, code));
            vm.SearchText = "aday";
            await vm.SearchCustomersAsync();
        }
        else
        {
            fixture.ReadDetails = _ => Task.FromResult(new BankApiResult<BankRequestsDto>(null, 409, code));
            await vm.SelectCustomerAsync(vm.Proposal!.Id);
        }

        Assert.False(actions.CanConfirm);
        Assert.Null(vm.SelectedCustomer);
        Assert.Empty(vm.Receipts);
        if (code == "wpf-customer-purged")
        {
            Assert.Equal(message, vm.RequestNotice);
            Assert.Null(vm.Proposal);
            Assert.False(vm.CanOpenLocalCustomer);
            Assert.Equal(0, refreshes);
            fixture.ReadDetails = _ => Task.FromResult(Ok(Details()));
            await vm.SelectCustomerAsync(Guid.Parse(other.Id));
            Assert.True(actions.CanConfirm);
        }
        else
        {
            Assert.Equal(message, vm.DecisionBlockReason);
            Assert.False(actions.CanInteract);
            Assert.False(actions.CanDecline);
            Assert.Null(vm.OpenedItem.Description);
            await actions.DeclineAsync();
            await vm.SelectCustomerAsync(Guid.Parse(other.Id));
            Assert.Equal(search ? 1 : 2, fixture.Reads.Count);
            Assert.Equal(1, refreshes);
        }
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
