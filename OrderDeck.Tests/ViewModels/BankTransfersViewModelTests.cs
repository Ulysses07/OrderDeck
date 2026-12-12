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
        public BankTransfersViewModel ViewModel { get; }

        public Fixture()
        {
            ViewModel = new BankTransfersViewModel(() => Observation, (scope, state, cursor, token) =>
            {
                var read = new Read(state, cursor, scope, token);
                Reads.Add(read);
                return Reply(read);
            }, Time);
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
        await fixture.ViewModel.ObserveAsync();

        fixture.ViewModel.Rows.Should().Equal(newRow);
        fixture.Reads.Should().HaveCount(2);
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
