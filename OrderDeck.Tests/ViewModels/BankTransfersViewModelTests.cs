using FluentAssertions;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.ViewModels;

public sealed class BankTransfersViewModelTests
{
    private sealed record Read(string State, string? Cursor, BankStateObservation Scope, CancellationToken Token);

    private sealed class Fixture
    {
        public readonly ManualTimeProvider Time = new();
        public readonly List<Read> Reads = [];
        public BankStateObservation? Observation { get; set; } = Scope();
        public Func<Read, Task<BankApiResult<BankTransferPage>>> Reply { get; set; } =
            _ => Task.FromResult(Page(null));
        public Func<Guid, Guid, CancellationToken, Task<BankApiResult<BankRequestsDto>>>? ReadDetails { get; set; }
        public BankTransfersViewModel ViewModel { get; }

        public Fixture()
        {
            ViewModel = new BankTransfersViewModel(() => Observation, (scope, state, cursor, token) =>
            {
                var read = new Read(state, cursor, scope, token);
                Reads.Add(read);
                return Reply(read);
            });
        }
    }

    [Fact]
    public async Task Kapali_cekmecede_liste_istegi_yok()
    {
        var fixture = new Fixture();
        var viewModel = fixture.ViewModel;
        await viewModel.ObserveAsync();
        await viewModel.RefreshAsync();
        await viewModel.LoadNextPageAsync();
        fixture.Reads.Should().BeEmpty();

        await viewModel.ActivateAsync();
        viewModel.Deactivate();
        fixture.Time.Advance(TimeSpan.FromMinutes(1));
        await viewModel.ObserveAsync();

        fixture.Reads.Should().ContainSingle().Which.State.Should().Be("awaiting");
        viewModel.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task BS1_Eslesmeyen_listesi_kesintide_korunur_ayni_sayacla_yenilenir()
    {
        var fixture = new Fixture();
        var list = fixture.ViewModel;
        await list.ActivateAsync();
        var row = Item() with { Decision = "unmatched" };
        fixture.Reply = _ => Task.FromResult(Page(null, row));
        await list.SelectLaneAsync(BankTransferLane.Unmatched);
        var scope = fixture.Observation!;

        fixture.Observation = scope with { IsStale = true };
        await list.ObserveAsync();
        await list.RefreshAsync();
        Assert.Same(row, Assert.Single(list.Rows));
        Assert.Equal(BankTransferLane.Unmatched, list.Lane);
        Assert.Equal(2, fixture.Reads.Count);

        var updated = row with { DecisionRevision = row.DecisionRevision + 1 };
        fixture.Reply = _ => Task.FromResult(Page(null, updated));
        fixture.Observation = scope with { ObservedAt = scope.ObservedAt.AddSeconds(30) };
        await list.ObserveAsync();
        Assert.Equal(BankTransferLane.Unmatched, list.Lane);
        Assert.Same(updated, Assert.Single(list.Rows));
        Assert.Equal(3, fixture.Reads.Count);
        Assert.Equal("unmatched", fixture.Reads[^1].State);
    }

    [Fact]
    public async Task Ayni_sayacla_degisen_satir_gelir()
    {
        var fixture = new Fixture();
        var oldRow = Item();
        var newRow = Item();
        fixture.Reply = _ => Task.FromResult(Page(null, oldRow));
        await fixture.ViewModel.ActivateAsync();

        fixture.Reply = _ => Task.FromResult(Page(null, newRow));
        fixture.Time.Advance(TimeSpan.FromSeconds(29));
        await fixture.ViewModel.ObserveAsync();
        fixture.ViewModel.Rows.Should().Equal(oldRow);
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        fixture.Observation = fixture.Observation! with { ObservedAt = fixture.Time.GetUtcNow() };
        await fixture.ViewModel.ObserveAsync();

        fixture.ViewModel.Rows.Should().Equal(newRow);
        fixture.Reads.Should().HaveCount(2);
    }

    [Fact]
    public async Task IkiPc_AradaAcilanListe_IlkYeniKalpAtisindaYenilenir()
    {
        var fixture = new Fixture();
        var first = fixture.Observation! with { ObservedAt = fixture.Time.GetUtcNow() };
        fixture.Observation = first;
        var row = Item();
        fixture.Reply = _ => Task.FromResult(Page(null, row));
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        await fixture.ViewModel.ActivateAsync();
        fixture.ViewModel.Rows.Should().Equal(row);

        // Diğer PC yanıtladı. Çekmece açıldıktan yalnız 29 saniye sonra yeni tur geldi.
        fixture.Reply = _ => Task.FromResult(Page(null));
        fixture.Time.Advance(TimeSpan.FromSeconds(29));
        var second = first with { ObservedAt = fixture.Time.GetUtcNow(), Bank = first.Bank! with { Awaiting = 0 } };
        fixture.Observation = second;
        await fixture.ViewModel.ObserveAsync();
        fixture.ViewModel.Rows.Should().BeEmpty();
        fixture.Reads.Should().HaveCount(2);

        fixture.Time.Advance(TimeSpan.FromSeconds(30));
        await fixture.ViewModel.ObserveAsync();
        fixture.Reads.Should().HaveCount(2);
        fixture.Observation = second with { ObservedAt = fixture.Time.GetUtcNow() };
        await fixture.ViewModel.ObserveAsync();
        fixture.Reads.Should().HaveCount(3);
    }

    [Fact]
    public async Task OkumaSurerken_DegisenSayacAyniZamanDamgasiylaDaKaybolmaz()
    {
        var fixture = new Fixture();
        var delayed = new TaskCompletionSource<BankApiResult<BankTransferPage>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Reply = _ => delayed.Task;
        var opening = fixture.ViewModel.ActivateAsync();
        var first = fixture.Observation!;
        var current = Item();
        fixture.Observation = first with { Bank = first.Bank! with { Awaiting = 2 } };
        fixture.Reply = _ => Task.FromResult(Page(null, current));
        var refresh = fixture.ViewModel.ObserveAsync();
        var duplicate = fixture.ViewModel.ObserveAsync();
        delayed.SetResult(Page(null, Item()));
        await Task.WhenAll(opening, refresh, duplicate);

        fixture.Reads.Should().HaveCount(2);
        fixture.Reads[^1].Scope.Should().Be(fixture.Observation);
        fixture.ViewModel.Rows.Should().Equal(current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnayAyrintisi_DurdurmaVeKapatmada_HareketVerisiniTemizler(bool stopped)
    {
        var fixture = new Fixture();
        var list = fixture.ViewModel;
        var customer = new BankCustomerRef(Guid.NewGuid().ToString("N"), "sentetik", "TikTok");
        var payment = Item() with { Decision = "approved", Customer = customer, PaymentId = Guid.NewGuid() };
        var full = payment with
        {
            Description = "Maskeli açıklama", IbanMasked = "••••", AskReasons = [new("sample", "Örnek neden")],
            Proposal = customer, Candidates = [customer], Layer = "sample", Requests = new(false, [], [], [])
        };
        await list.ActivateAsync();
        fixture.Reply = _ => Task.FromResult(Page(null, full));
        await list.SelectLaneAsync(BankTransferLane.Approved);
        using var detail = await OpenDetailAsync(fixture);
        Assert.NotNull(detail.OpenedItem.Description);
        BankRevertRequest? sent = null;
        using var revert = new BankTransferRevertViewModel(fixture.Observation!, detail, (_, _, request, _) =>
        {
            sent = request;
            return Task.FromResult(new BankApiResult<BankRevertResultDto>(
                new("unmatched", 2, "rejected", false, false, false), 200, null));
        }, (_, _, _, _) => throw new InvalidOperationException(), (_, _) => Task.CompletedTask);
        revert.SelectedReasonCode = "wrong-customer";

        var delayed = new TaskCompletionSource<BankApiResult<BankTransferPage>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Reply = _ => delayed.Task;
        var pending = list.RefreshAsync();
        var previous = fixture.Reads[^1];
        var scope = fixture.Observation!;
        fixture.Observation = scope with { Bank = scope.Bank! with { Enabled = false, Stopped = stopped } };
        var fresh = new TaskCompletionSource<BankApiResult<BankTransferPage>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Reply = _ => fresh.Task;
        var reading = list.ObserveAsync();
        Assert.True(previous.Token.IsCancellationRequested);
        Assert.Empty(list.Rows);
        Assert.Null(detail.OpenedItem.Description);
        Assert.Null(detail.OpenedItem.IbanMasked);
        Assert.Empty(detail.OpenedItem.AskReasons);
        Assert.Null(detail.Proposal);
        Assert.Empty(detail.Candidates);
        Assert.Null(detail.OpenedItem.Requests);

        fresh.SetResult(Page(null, payment));
        await reading;
        delayed.SetResult(Page(null, full));
        await pending;
        Assert.Equal("approved", fixture.Reads[^1].State);
        Assert.Null(Assert.Single(list.Rows).Description);
        Assert.Null(detail.OpenedItem.IbanMasked);
        Assert.Equal(payment.Amount, detail.OpenedItem.Amount);
        Assert.Equal(Guid.Parse(customer.Id), detail.PaymentCustomer!.Id);
        Assert.True(revert.CanRevert);
        await revert.RevertAsync();
        Assert.Equal(payment.DecisionRevision, Assert.IsType<BankRevertRequest>(sent).DecisionRevision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcikKarar_ListeAgHatasinda_YenidenSecimeKadarYazamaz(bool started)
    {
        var fixture = new Fixture();
        var scope = fixture.Observation!;
        fixture.Observation = scope with { Bank = scope.Bank! with { FeedStale = true } };
        var row = Item() with
        {
            Proposal = new(Guid.NewGuid().ToString("N"), null, null), Requests = new(false, [], [], [])
        };
        fixture.Reply = _ => Task.FromResult(Page(null, row));
        await fixture.ViewModel.ActivateAsync();
        using var detail = await OpenDetailAsync(fixture);
        var reply = new TaskCompletionSource<BankApiResult<BankDecisionResultDto>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = new List<CancellationToken>();
        var results = new List<string>();
        using var actions = new BankTransferDecisionActions(detail, () => true, (_, _, _, ct) =>
        {
            posts.Add(ct);
            return reply.Task;
        }, (_, message) => { results.Add(message); return Task.CompletedTask; });
        Assert.True(actions.CanConfirm);
        Assert.True(actions.CanDecline);
        var sending = started ? actions.ConfirmAsync() : Task.CompletedTask;
        fixture.Reply = _ => Task.FromResult(new BankApiResult<BankTransferPage>(null, 0, "network"));
        await fixture.ViewModel.RefreshAsync();
        Assert.False(actions.CanConfirm);
        Assert.False(actions.CanDecline);
        Assert.False(detail.TryBuildConfirm(Guid.NewGuid(), out _));
        fixture.Reply = _ => Task.FromResult(Page(null, row));
        await fixture.ViewModel.RefreshAsync();
        reply.SetResult(new(new("approved", 2), 200, null));
        await sending;
        await actions.ConfirmAsync();
        await actions.DeclineAsync();
        Assert.Equal(started ? 1 : 0, posts.Count);
        if (started)
        {
            Assert.False(Assert.Single(posts).IsCancellationRequested);
            Assert.Equal("Havale onaylandı.", Assert.Single(results));
        }
        using var fresh = await OpenDetailAsync(fixture);
        Assert.True(fresh.CanConfirm);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IkinciSayfadakiHavale_IlkSayfaYenilenince_DekontuMusteridenDogrular(bool success)
    {
        var fixture = new Fixture();
        var list = fixture.ViewModel;
        var customer = Guid.NewGuid();
        var request = new BankRequestRowDto(Guid.NewGuid(), 8, $"session:{Guid.NewGuid():N}",
            "delivered", 100m, 100m, 100m, DateTimeOffset.UnixEpoch, null, false, false, false, false, false);
        var row = Item() with
        {
            Proposal = new(customer.ToString("N"), null, null), Requests = new(false, [request], [], [])
        };
        var first = Enumerable.Range(0, 50).Select(_ => Item()).ToArray();
        var cursor = Guid.NewGuid().ToString("N");
        fixture.Reply = read => Task.FromResult(read.Cursor is null ? Page(cursor, first) : Page(null, row));
        await list.ActivateAsync();
        await list.LoadNextPageAsync();
        Assert.Equal(51, list.Rows.Count);
        using var detail = await OpenDetailAsync(fixture, list.Rows[50]);
        var choice = Assert.Single(detail.Requests);
        choice.IsSelected = true;
        Assert.True(detail.CanConfirm);
        Assert.Null(detail.ReceiptNotice);

        var pending = new TaskCompletionSource<BankApiResult<BankRequestsDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new List<(Guid Transfer, Guid Customer)>();
        fixture.ReadDetails = (transferId, customerId, _) =>
        {
            reads.Add((transferId, customerId));
            return pending.Task;
        };
        detail.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(detail.CanConfirm) && (detail.CanConfirm || detail.DecisionBlockReason is not null))
                finished.TrySetResult();
        };
        var scope = fixture.Observation!;
        fixture.Observation = scope with { ObservedAt = scope.ObservedAt.AddSeconds(30) };
        await list.ObserveAsync();
        Assert.Equal(50, list.Rows.Count);
        Assert.Equal((row.Id, customer), Assert.Single(reads));
        Assert.False(detail.TryBuildConfirm(Guid.NewGuid(), out _));

        var approved = new BankReceiptDto(Guid.NewGuid(), "approved", row.Amount, row.OccurredAt, row.Proposal);
        pending.SetResult(success
            ? new(new(false, [request with { Version = request.Version + 1 }], [approved], []), 200, null)
            : new(null, 0, "network"));
        await finished.Task.WaitAsync(TestPatience.Upper);
        if (!success)
        {
            Assert.Contains("yeniden seçin", detail.DecisionBlockReason);
            await list.RefreshAsync();
            Assert.Single(reads);
            Assert.False(detail.TryBuildConfirm(Guid.NewGuid(), out _));
            return;
        }
        Assert.Equal(approved, Assert.Single(detail.Receipts));
        Assert.Contains("iki ayrı ödeme", detail.ReceiptNotice);
        Assert.Same(choice, Assert.Single(detail.Requests));
        Assert.True(detail.TryBuildConfirm(Guid.NewGuid(), out var intent));
        Assert.Equal(row.DecisionRevision, intent!.Request.DecisionRevision);
        Assert.Equal(new BankConfirmRequestRow(request.RecordId, request.Version), Assert.Single(intent.Request.PaymentRequests!));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task EskiListeYaniti_MusterininGuncelDekontunuVeKirasiniEzmez(bool listFirst, bool leased)
    {
        var fixture = new Fixture();
        var customer = Guid.NewGuid();
        var pending = new BankReceiptDto(Guid.NewGuid(), "pending", 100m, DateTimeOffset.UnixEpoch, null);
        var row = Item() with
        {
            Proposal = new(customer.ToString("N"), null, null), Requests = new(false, [], [pending], [])
        };
        var approved = pending with { Status = "approved", Customer = row.Proposal };
        fixture.Reply = _ => Task.FromResult(Page(null, row));
        await fixture.ViewModel.ActivateAsync();
        using var detail = await OpenDetailAsync(fixture);

        var page = new TaskCompletionSource<BankApiResult<BankTransferPage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new TaskCompletionSource<BankApiResult<BankRequestsDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Reply = _ => page.Task;
        var listRead = fixture.ViewModel.RefreshAsync();
        var current = new BankApiResult<BankRequestsDto>(new(leased, [], [approved], []), 200, null);
        var reads = 0;
        fixture.ReadDetails = (_, _, _) => ++reads == 1 ? requests.Task : Task.FromResult(current);
        var selecting = detail.SelectCustomerAsync(customer);
        Assert.Equal(1, reads);
        Assert.False(detail.CanConfirm);
        if (listFirst)
        {
            page.SetResult(Page(null, row));
            await listRead;
            Assert.False(detail.CanConfirm);
        }
        requests.SetResult(current);
        await selecting;
        if (!listFirst)
        {
            Assert.Contains("iki ayrı ödeme", detail.ReceiptNotice);
            page.SetResult(Page(null, row));
            await listRead;
        }
        Assert.Equal(approved, Assert.Single(detail.Receipts));
        Assert.Contains("iki ayrı ödeme", detail.ReceiptNotice);
        Assert.Equal(leased, detail.RequestInProgress);
        Assert.Equal(!leased, detail.CanConfirm);
    }

    [Fact]
    public async Task SayacDegisirse_AyniListeSatirindaDa_DekontlarYenidenOkunur()
    {
        var fixture = new Fixture();
        var row = Item() with
        {
            Proposal = new(Guid.NewGuid().ToString("N"), null, null), Requests = new(false, [], [], [])
        };
        fixture.Reply = _ => Task.FromResult(Page(null, row));
        await fixture.ViewModel.ActivateAsync();
        using var detail = await OpenDetailAsync(fixture);
        var approved = new BankReceiptDto(Guid.NewGuid(), "approved", row.Amount, row.OccurredAt, row.Proposal);
        var reads = 0;
        fixture.ReadDetails = (_, _, _) =>
        {
            reads++;
            return Task.FromResult(new BankApiResult<BankRequestsDto>(new(false, [], [approved], []), 200, null));
        };
        await fixture.ViewModel.RefreshAsync();
        Assert.Equal(0, reads);
        var scope = fixture.Observation!;
        fixture.Observation = scope with { Bank = scope.Bank! with { Awaiting = 2 } };
        await fixture.ViewModel.ObserveAsync();
        Assert.Equal(1, reads);
        Assert.Contains("iki ayrı ödeme", detail.ReceiptNotice);
    }

    private static async Task<BankTransferDecisionViewModel> OpenDetailAsync(Fixture fixture, BankTransferItem? target = null)
    {
        var list = fixture.ViewModel;
        BankTransferDecisionViewModel? opened = null;
        list.ShowDetailsAsync = (row, scope, current) =>
        {
            opened = new BankTransferDecisionViewModel(row, scope, () => fixture.Observation, current,
                (_, transferId, customerId, ct) => fixture.ReadDetails?.Invoke(transferId, customerId, ct)
                    ?? Task.FromResult(new BankApiResult<BankRequestsDto>(row.Requests, 200, null)),
                (_, _, _) => throw new InvalidOperationException());
            list.SelectionContextChanged += opened.RefreshContext;
            list.ListReadFailed += opened.OnListReadFailed;
            list.PageRead += opened.OnPageRead;
            return opened.InitializeAsync();
        };
        await list.OpenDetailsCommand.ExecuteAsync(target ?? Assert.Single(list.Rows));
        return Assert.IsType<BankTransferDecisionViewModel>(opened);
    }

    [Fact]
    public async Task Geciken_eski_sayfa_yeni_imleci_ezmez()
    {
        var fixture = new Fixture();
        var oldRow = Item();
        var freshRow = Item();
        var secondRow = Item();
        var oldNext = new TaskCompletionSource<BankApiResult<BankTransferPage>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Reply = read => read.Cursor is null
            ? Task.FromResult(Page("eski-imlec", oldRow)) : oldNext.Task;
        await fixture.ViewModel.ActivateAsync();
        var outstanding = fixture.ViewModel.LoadNextPageAsync();
        await fixture.ViewModel.LoadNextPageAsync();
        fixture.Reads.Should().HaveCount(2);

        fixture.Observation = Scope();
        fixture.Reply = read => Task.FromResult(read.Cursor is null
            ? Page("guncel-imlec", freshRow) : Page(null, freshRow, secondRow));
        await fixture.ViewModel.ObserveAsync();
        fixture.Reads[1].Token.IsCancellationRequested.Should().BeTrue();
        oldNext.SetResult(Page("gec-yanit-imleci", oldRow));
        await outstanding;
        await fixture.ViewModel.LoadNextPageAsync();

        fixture.Reads[^1].Cursor.Should().Be("guncel-imlec");
        fixture.ViewModel.Rows.Should().Equal(freshRow, secondRow);
        fixture.ViewModel.CanLoadNextPage.Should().BeFalse();
    }

    [Fact]
    public async Task Acik_ayrintinin_satiri_liste_yenilemesinde_degismez_yeni_sekme_oturumuna_tasinmaz()
    {
        var fixture = new Fixture();
        var row = Item();
        fixture.Reply = _ => Task.FromResult(Page(null, row));
        BankTransferItem? opened = null;
        Func<bool>? isCurrent = null;
        var invalidated = false;
        fixture.ViewModel.ShowDetailsAsync = (selected, _, check) =>
        {
            opened = selected;
            isCurrent = check;
            return Task.CompletedTask;
        };

        await fixture.ViewModel.ActivateAsync();
        await fixture.ViewModel.OpenDetailsCommand.ExecuteAsync(row);
        opened.Should().BeSameAs(row);
        isCurrent.Should().NotBeNull();
        isCurrent!().Should().BeTrue();
        fixture.ViewModel.SelectionContextChanged += () => invalidated |= !isCurrent();

        fixture.Reply = _ => Task.FromResult(Page(null, row with { DecisionRevision = row.DecisionRevision + 1 }));
        await fixture.ViewModel.RefreshAsync();
        isCurrent().Should().BeTrue();
        invalidated.Should().BeFalse();
        opened!.DecisionRevision.Should().Be(1);

        fixture.ViewModel.Deactivate();
        invalidated.Should().BeTrue();
        await fixture.ViewModel.ActivateAsync();
        isCurrent().Should().BeFalse();
    }

    [Fact]
    public async Task Basarisiz_okuma_bos_liste_gostermez()
    {
        var fixture = new Fixture();
        fixture.Reply = _ => Task.FromResult(Page("eski-imlec", Item()));
        await fixture.ViewModel.ActivateAsync();
        fixture.Reply = _ => Task.FromResult(new BankApiResult<BankTransferPage>(null, 0, "network"));
        await fixture.ViewModel.RefreshAsync();

        fixture.ViewModel.Rows.Should().BeEmpty();
        fixture.ViewModel.CanLoadNextPage.Should().BeFalse();
        fixture.ViewModel.HasLoaded.Should().BeFalse();
        fixture.ViewModel.Error.Should().Contain("okunamadı");
    }

    [Fact]
    public async Task Durdurulmus_bankada_yalniz_onaylananlar_okunur()
    {
        var fixture = new Fixture();
        var observed = fixture.Observation!;
        fixture.Observation = observed with
        {
            Bank = observed.Bank! with { Enabled = false, Stopped = true, ShippingPending = 3 },
        };
        await fixture.ViewModel.ActivateAsync();
        await fixture.ViewModel.SelectLaneAsync(BankTransferLane.Unmatched);

        fixture.Reads.Should().ContainSingle().Which.State.Should().Be("approved");
        fixture.ViewModel.ShippingPending.Should().Be(3);
        fixture.ViewModel.Status.Should().Contain("durduruldu");
    }

    [Fact]
    public async Task Yenile_taze_kapsamla_sorular_kapandiysa_bekleyenleri_okumaz()
    {
        var fixture = new Fixture();
        await fixture.ViewModel.ActivateAsync();
        var observed = fixture.Observation!;
        fixture.Observation = observed with { Bank = observed.Bank! with { Enabled = false, Stopped = true } };

        await fixture.ViewModel.RefreshAsync();

        fixture.Reads.Select(read => read.State).Should().Equal("awaiting", "approved");
        fixture.ViewModel.Lane.Should().Be(BankTransferLane.Approved);
    }

    [Fact]
    public async Task Eski_sunucuda_dogrulanmamis_sayac_liste_istegi_acmaz()
    {
        var fixture = new Fixture();
        var observed = fixture.Observation!;
        fixture.Observation = observed with { Bank = observed.Bank! with { WpfScopeVerified = false } };
        await fixture.ViewModel.ActivateAsync();

        fixture.Reads.Should().BeEmpty();
        fixture.ViewModel.Error.Should().NotBeNullOrEmpty();
    }

    private static BankStateObservation Scope() => new(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(),
        new BankCountDto(true, false, true, 1, 0, null, 0, 0, false, WpfScopeVerified: true),
        false, DateTimeOffset.UnixEpoch);

    private static BankApiResult<BankTransferPage> Page(string? cursor, params BankTransferItem[] rows) =>
        new(new BankTransferPage(rows, cursor), 200, null);

    private static BankTransferItem Item() => new(
        Guid.NewGuid(), 1, "awaiting", 100m, DateTimeOffset.UnixEpoch,
        null, null, false, null, null, null, [], [], null, null, null, null, null, null, null,
        false, null, null, null);
}
