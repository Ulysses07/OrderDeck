using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Licensing.Api.Models;
using static OrderDeck.App.ViewModels.BankTransferDecisionActions;

namespace OrderDeck.Tests.App;

public sealed class BankTransfersDrawerTests
{
    private const int Revision = 17;
    private static readonly DateTimeOffset At = new(2026, 6, 1, 10, 15, 0, TimeSpan.Zero);

    [Fact]
    public void Havale_ayrinti_cekmecesinde_bekleyen_onay_dugmeyi_kilitler()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var fixture = new Fixture();
            var response = new TaskCompletionSource<BankApiResult<BankDecisionResultDto>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Reply = ct => response.Task.WaitAsync(ct);
            var drawer = new Drawer("Havale ayrıntısı");
            var view = BankTransferDecisionDrawer.Create(drawer, fixture.Detail, fixture.Actions);
            try
            {
                view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent, view));
                var size = new Size(560, 700);
                view.Measure(size);
                view.Arrange(new Rect(size));
                view.UpdateLayout();
                ThemeTestHost.Pump();
                var confirm = Assert.IsType<Button>(view.FindName("ConfirmButton"));
                Assert.True(confirm.IsEnabled);

                confirm.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, confirm));
                ThemeTestHost.Pump();
                Assert.True(fixture.Actions.IsBusy);
                Assert.False(confirm.IsEnabled);
                Assert.Empty(fixture.Refreshes);

                confirm.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, confirm));
                Assert.Equal(Operation.Confirm, Assert.Single(fixture.Writes).Action);

                response.SetResult(Ok("approved"));
                Assert.True(WpfWait.Until(() => !fixture.Actions.IsBusy));
                Assert.Equal(new Completion(fixture.Detail.OpenedItem.Id, "Havale onaylandı."),
                    Assert.Single(fixture.Refreshes));
                Assert.Single(fixture.Writes);
            }
            finally
            {
                drawer.Close(false);
            }
        });

        Assert.Null(error);
    }

    [Fact]
    public async Task Cift_tiklama_tek_karar_gonderir()
    {
        using var fixture = new Fixture();
        await fixture.Detail.InitializeAsync();
        fixture.Detail.SelectedReceipt = fixture.Receipt;
        var response = fixture.HoldWrite();

        var submitted = fixture.Actions.ConfirmAsync();
        Assert.True(fixture.Actions.IsBusy);
        Assert.False(fixture.Actions.CanInteract);
        await fixture.Actions.ConfirmAsync();
        await fixture.Actions.DeclineAsync();

        var sent = Assert.Single(fixture.Writes);
        Assert.Equal(Operation.Confirm, sent.Action);
        Assert.Equal(fixture.Detail.OpenedItem.Id, sent.TransferId);
        var request = Assert.IsType<BankConfirmRequest>(sent.Request);
        fixture.Detail.Requests[0].IsSelected = false;
        fixture.Detail.SelectedReceipt = null;

        Assert.Equal(fixture.CustomerId.ToString("N"), request.WpfCustomerId);
        Assert.Equal(Revision, request.DecisionRevision);
        Assert.True(request.RequestId is { } requestId && requestId != Guid.Empty);
        Assert.Equal(fixture.Receipt.PaymentId, request.ReceiptPaymentId);
        Assert.Equal("pending", request.ReceiptStatus);
        Assert.Equal(new BankConfirmRequestRow(fixture.Request.RecordId, fixture.Request.Version),
            Assert.Single(request.PaymentRequests!));

        response.SetResult(Ok("approved"));
        await submitted;
        await fixture.Actions.ConfirmAsync();

        Assert.False(fixture.Actions.IsBusy);
        Assert.False(fixture.Actions.CanInteract);
        Assert.Equal("Havale onaylandı.", fixture.Actions.ResultMessage);
        Assert.Equal(new Completion(sent.TransferId, "Havale onaylandı."), Assert.Single(fixture.Refreshes));
        Assert.Single(fixture.Writes);
    }

    [Theory]
    [InlineData(409, "stale", "Bilgi değişti, yenilendi")]
    [InlineData(409, "already-decided", "Başka yerde yanıtlandı")]
    [InlineData(409, "matching-stopped", "Banka bağlantısı durduruldu")]
    [InlineData(409, "questions-off", "Havale soruları kapalı")]
    [InlineData(409, "wpf-customer-purged", "Müşteri silinmiş; başka müşteri seçin")]
    [InlineData(409, "client-update-required", "Bu havale fazla ödeme içeriyor; uygulamayı güncelleyin ya da web panelinden onaylayın")]
    [InlineData(409, "revert-window", "Bu onayı hesap sahibi geri alabilir")]
    [InlineData(400, "invalid-request", "Havale kararı geçersiz. Listeyi yenileyin.")]
    [InlineData(401, null, "Oturum doğrulanamadı. Yeniden giriş yapın.")]
    [InlineData(403, null, "Havale kararı için yetkiniz yok.")]
    [InlineData(404, null, "Havale bulunamadı.")]
    [InlineData(200, "invalid-response", "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.")]
    [InlineData(503, null, "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.")]
    [InlineData(0, "network", "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.")]
    public async Task Bayat_cevap_otomatik_tekrar_gondermez(int status, string? code, string message)
    {
        using var fixture = new Fixture();
        fixture.Reply = _ => Task.FromResult(new BankApiResult<BankDecisionResultDto>(null, status, code));

        await fixture.Actions.DeclineAsync();
        await fixture.Actions.DeclineAsync();

        Assert.Single(fixture.Writes);
        Assert.Equal(message, fixture.Actions.ResultMessage);
        Assert.Equal(new Completion(null, message), Assert.Single(fixture.Refreshes));
        Assert.False(fixture.Actions.CanInteract);
    }

    [Theory]
    [InlineData("awaiting", nameof(Operation.Decline), "unmatched", "Öneri reddedildi.")]
    [InlineData("unmatched", nameof(Operation.Dismiss), "dismissed", "Havale kapatıldı.")]
    [InlineData("dismissed", nameof(Operation.Restore), "unmatched", "Havale geri açıldı.")]
    public async Task Gecerli_karar_satirin_revizyonunu_ve_istek_kimligini_tasir(
        string state, string operation, string nextState, string message)
    {
        using var fixture = new Fixture(state);
        fixture.Reply = _ => Task.FromResult(Ok(nextState));
        var actions = fixture.Actions;
        var action = Enum.Parse<Operation>(operation);
        Assert.Equal(state != "dismissed", actions.CanReview);
        Assert.Equal(state == "dismissed", actions.CanRestore);

        switch (action)
        {
            case Operation.Decline:
                await actions.DeclineAsync();
                break;
            case Operation.Dismiss:
                actions.DismissReason = "other";
                actions.DismissNote = new string('a', MaxDismissNoteLength);
                await actions.DismissAsync();
                break;
            case Operation.Restore:
                await actions.RestoreAsync();
                break;
        }

        var sent = Assert.Single(fixture.Writes);
        Assert.Equal(action, sent.Action);
        var (revision, requestId) = sent.Request switch
        {
            BankDismissRequest dismiss => (dismiss.DecisionRevision, dismiss.RequestId),
            BankDecisionRequest decision => (decision.DecisionRevision, decision.RequestId),
            _ => throw new InvalidOperationException()
        };
        Assert.Equal(Revision, revision);
        Assert.True(requestId is { } id && id != Guid.Empty);
        if (action == Operation.Dismiss)
        {
            var dismiss = Assert.IsType<BankDismissRequest>(sent.Request);
            Assert.Equal("other", dismiss.Reason);
            Assert.Equal(new string('a', MaxDismissNoteLength), dismiss.Note);
        }
        else Assert.IsType<BankDecisionRequest>(sent.Request);

        Assert.Equal(fixture.Detail.OpenedItem.Id, sent.TransferId);
        Assert.Equal(new Completion(sent.TransferId, message), Assert.Single(fixture.Refreshes));
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData("unsupported", 0)]
    [InlineData("own-transfer", 1)]
    [InlineData("other", MaxDismissNoteLength + 1)]
    public async Task Gecersiz_kapatma_gonderilmez(string? reason, int noteLength)
    {
        using var fixture = new Fixture("unmatched");
        fixture.Actions.DismissReason = reason;
        fixture.Actions.DismissNote = new string('a', noteLength);

        Assert.False(fixture.Actions.CanDismiss);
        await fixture.Actions.DismissAsync();

        Assert.Empty(fixture.Writes);
        Assert.Empty(fixture.Refreshes);
        Assert.True(fixture.Actions.CanInteract);
    }

    [Fact]
    public async Task Baska_gerekceye_gecince_onceki_not_gonderilmez()
    {
        using var fixture = new Fixture("unmatched");
        fixture.Reply = _ => Task.FromResult(Ok("dismissed"));
        fixture.Actions.DismissReason = "other";
        fixture.Actions.DismissNote = "fixture-note";
        fixture.Actions.DismissReason = "refund";

        await fixture.Actions.DismissAsync();

        var dismiss = Assert.IsType<BankDismissRequest>(Assert.Single(fixture.Writes).Request);
        Assert.Equal("refund", dismiss.Reason);
        Assert.Null(dismiss.Note);
    }

    [Fact]
    public async Task Canli_yazma_izni_yokken_gondermez()
    {
        using var fixture = new Fixture { CanWrite = false };
        await fixture.Detail.InitializeAsync();
        Assert.True(fixture.Detail.CanConfirm);
        Assert.False(fixture.Actions.CanInteract);
        await fixture.Actions.ConfirmAsync();
        await fixture.Actions.DeclineAsync();
        Assert.Empty(fixture.Writes);

        fixture.CanWrite = true;
        fixture.Actions.RefreshContext();
        Assert.True(fixture.Actions.CanConfirm);
    }

    [Theory]
    [InlineData("approved", false)]
    [InlineData("awaiting", true)]
    [InlineData("unmatched", false)]
    [InlineData("dismissed", false)]
    public async Task Satir_durumuna_uyumsuz_karar_gonderilmez(string state, bool deleted)
    {
        using var fixture = new Fixture(state, deleted);
        if (state != "dismissed") await fixture.Actions.RestoreAsync();
        await fixture.Actions.DeclineAsync();
        if (state != "unmatched")
        {
            fixture.Actions.DismissReason = "refund";
            await fixture.Actions.DismissAsync();
        }

        Assert.Empty(fixture.Writes);
        Assert.Empty(fixture.Refreshes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Kapanan_veya_oturumu_degisen_ayrintiya_gec_cevap_islenmez(bool close)
    {
        using var fixture = new Fixture();
        var response = fixture.HoldWrite();
        var submitted = fixture.Actions.DeclineAsync();
        var sent = Assert.Single(fixture.Writes);

        if (close) fixture.Actions.Dispose();
        else
        {
            fixture.CurrentScope = fixture.OpenedScope with { AuthGeneration = fixture.OpenedScope.AuthGeneration + 1 };
            fixture.Actions.RefreshContext();
        }
        Assert.True(sent.Token.IsCancellationRequested);

        response.SetResult(Ok("unmatched"));
        await submitted;

        Assert.Null(fixture.Actions.ResultMessage);
        Assert.Empty(fixture.Refreshes);
        Assert.False(fixture.Actions.IsBusy);
        Assert.False(fixture.Actions.CanInteract);
    }

    [Fact]
    public async Task Tasimanin_reddettigi_eski_oturum_icin_sonuc_gosterilmez()
    {
        using var fixture = new Fixture();
        fixture.Reply = _ => Task.FromResult(new BankApiResult<BankDecisionResultDto>(null, 0, "account-changed"));

        await fixture.Actions.DeclineAsync();

        Assert.Single(fixture.Writes);
        Assert.Null(fixture.Actions.ResultMessage);
        Assert.Empty(fixture.Refreshes);
    }

    [Fact]
    public async Task Ag_hatasi_ayni_kapsamda_sonucu_belirsiz_gosterir_ve_listeyi_okur()
    {
        using var fixture = new Fixture();
        var response = fixture.HoldWrite();
        var submitted = fixture.Actions.DeclineAsync();
        fixture.CanWrite = false;
        response.SetException(new HttpRequestException());

        await submitted;

        const string message = "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.";
        Assert.Equal(message, fixture.Actions.ResultMessage);
        Assert.Equal(new Completion(null, message), Assert.Single(fixture.Refreshes));
        Assert.Single(fixture.Writes);
    }

    private sealed record Write(Operation Action, Guid TransferId, object Request, CancellationToken Token);
    private sealed record Completion(Guid? RowId, string Message);

    private sealed class Fixture : IDisposable
    {
        public Guid CustomerId { get; } = Guid.NewGuid();
        public BankReceiptDto Receipt { get; } = new(Guid.NewGuid(), "pending", 60m, At, null);
        public BankRequestRowDto Request { get; } = new(Guid.NewGuid(), 8, $"session:{Guid.NewGuid():N}",
            "delivered", 80m, 75m, 60m, At, At, false, false, false, false, true);
        public BankStateObservation OpenedScope { get; } = new(Guid.NewGuid(), Guid.NewGuid(), 4, Guid.NewGuid(),
            new BankCountDto(true, false, true, 1, 0, At, 0, 0, false, WpfScopeVerified: true), true, At);
        public BankStateObservation? CurrentScope { get; set; }
        public bool CanWrite { get; set; } = true;
        public BankTransferDecisionViewModel Detail { get; }
        public BankTransferDecisionActions Actions { get; }
        public List<Write> Writes { get; } = [];
        public List<Completion> Refreshes { get; } = [];
        public Func<CancellationToken, Task<BankApiResult<BankDecisionResultDto>>> Reply { get; set; } =
            _ => throw new InvalidOperationException("Unexpected decision write");

        public Fixture(string state = "awaiting", bool deleted = false)
        {
            CurrentScope = OpenedScope;
            var requests = new BankRequestsDto(false, [Request], [Receipt], []);
            var item = new BankTransferItem(Guid.NewGuid(), Revision, state, 60m, At,
                IbanMasked: null, Description: null, DescriptionPurged: false,
                Proposal: new BankCustomerRef(CustomerId.ToString("N"), null, null), ManualCustomer: null, Layer: null,
                Candidates: [], AskReasons: [], Requests: requests, DismissReason: null, DecidedAt: null,
                ApprovalSource: null, ApprovedBy: null, PaymentId: null, Customer: null, TransactionDeleted: deleted,
                ShipmentState: null, ShipmentReason: null, ShipmentDifference: null);
            Detail = new BankTransferDecisionViewModel(item, OpenedScope, () => CurrentScope, () => true,
                (_, _, _, _) => Task.FromResult(new BankApiResult<BankRequestsDto>(requests, 200, null)),
                (_, _, _) => throw new InvalidOperationException("Unexpected customer search"));
            Actions = new BankTransferDecisionActions(Detail, () => CanWrite, (operation, id, request, ct) =>
            {
                Writes.Add(new(operation, id, request, ct));
                return Reply(ct);
            }, (id, message) =>
            {
                Refreshes.Add(new(id, message));
                return Task.CompletedTask;
            });
        }

        public TaskCompletionSource<BankApiResult<BankDecisionResultDto>> HoldWrite()
        {
            var source = new TaskCompletionSource<BankApiResult<BankDecisionResultDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
            Reply = _ => source.Task;
            return source;
        }

        public void Dispose()
        {
            Actions.Dispose();
            Detail.Dispose();
        }
    }

    private static BankApiResult<BankDecisionResultDto> Ok(string decision) => new(new(decision, Revision + 1), 200, null);
}
