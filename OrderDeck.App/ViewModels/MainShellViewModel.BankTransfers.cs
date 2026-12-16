using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OrderDeck.App.Services;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Core.Storage;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

public sealed partial class MainShellViewModel
{
    private readonly IBankStateSource? _bankStateSource;
    private GelenOdemelerViewModel? _openGelenOdemeler;
    private Drawer? _gelenOdemelerDrawer;
    private BankTransferDecisionViewModel? _openBankDecision;
    private BankTransferDecisionActions? _bankDecisionActions;
    private BankTransferRevertViewModel? _bankRevertActions;
    private Drawer? _bankDecisionDrawer;
    // UI iş parçacığında tutulur. Çekmecenin kapanması HTTP işlemini bitirmez.
    private readonly HashSet<BankTransferDecisionViewModel> _bankPosts = [];
    private readonly List<Drawer> _bankCustomerDrawers = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingBankPayments), nameof(GelenOdemelerTooltip))]
    private long _pendingBankPaymentCount;

    public bool HasPendingBankPayments => PendingBankPaymentCount > 0;

    [ObservableProperty] private string? _manualShipmentSuccess;

    [RelayCommand]
    private void DismissManualShipmentSuccess() => ManualShipmentSuccess = null;

    public string GelenOdemelerTooltip => HasPendingBankPayments
        ? $"{DekontEkleViewModel.DrawerTitle} ({PendingBankPaymentCount})"
        : DekontEkleViewModel.DrawerTitle;

    private void OnBankStateChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.CheckAccess()) RefreshBankUi();
        else _dispatcher.InvokeAsync(RefreshBankUi);
    }

    private void RefreshBankUi()
    {
        if (_disposed || _bankStateSource is null) return;
        ClearStaleBankShippingNotices();

        // Olay sıra beklerken hesap, lisans ya da kopya değişmiş olabilir.
        var state = _bankStateSource.GetBankObservation();
        PendingBankPaymentCount = state?.Bank is { WpfScopeVerified: true } bank
            ? (long)bank.Awaiting + bank.ShippingPending
            : 0;
        // Son onay geri alındığında sayaç POST yanıtından önce düşebilir. Çekmece aynı kapsamda sonucu teslim eder.
        var finishingRevert = _bankRevertActions is { IsApproved: true } revert
            && (revert.IsBusy || revert.ResultMessage is not null);
        _openGelenOdemeler?.UpdateBankState(state, finishingBankRevert: finishingRevert);
        RefreshBankDecisionContext();
    }

    private void RefreshBankDecisionContext()
    {
        if (_openBankDecision is { } decision)
        {
            decision.RefreshContext();
            _bankDecisionActions?.RefreshContext();
            _bankRevertActions?.RefreshContext();
            if (!decision.IsCurrent)
            {
                // Üstte bağımsız bir çekmece varsa Finish yalnız sonucu tamamlar.
                // Bu yüzden kaydı Closed olayını beklemeden, en son açılandan başlayarak bırak.
                while (_bankCustomerDrawers.Count > 0)
                {
                    var child = _bankCustomerDrawers[^1];
                    UnregisterBankCustomerDrawer(child);
                    child.Finish(false);
                }
                _bankDecisionDrawer?.Finish(false);
            }
        }
    }

    private void RegisterBankCustomerDrawer(Drawer drawer)
    {
        _bankCustomerDrawers.Add(drawer);
        drawer.Closed += UnregisterBankCustomerDrawer;
    }

    private void UnregisterBankCustomerDrawer(Drawer drawer)
    {
        drawer.Closed -= UnregisterBankCustomerDrawer;
        _bankCustomerDrawers.Remove(drawer);
    }

    private Task<bool> ShowBankChildAsync(string title, Func<Drawer, object> buildContent)
    {
        if (_disposed || _drawers is null || _pages?.CurrentKey is not null
            || _bankDecisionDrawer is not { IsTop: true, Completion.IsCompleted: false }
            || _openBankDecision is not { IsCurrent: true })
            return Task.FromResult(false);

        return _drawers.ShowAsync(title, child =>
        {
            var content = buildContent(child);
            RegisterBankCustomerDrawer(child);
            return content;
        });
    }

    private Task ShowMissingBankCustomerAsync() => ShowBankChildAsync("Müşteri Detayı",
        child => MessageDrawer.ForNotice(child, "Bu müşterinin yerel kaydı bulunamadı.", DialogSeverity.Info));

    private async Task OpenDekontEkleAsync()
    {
        if (_drawers is null || _gelenOdemelerFactory is null || _disposed) return;

        // Sayfa şeritleri örtüyorsa önceki sonuç henüz okunamadı.
        if (_pages?.CurrentKey is null) ManualShipmentSuccess = null;
        var vm = _gelenOdemelerFactory();
        // Kısmi sonucu formun kapanmasını beklemeden göster. Satır içi hata
        // yalnız operatör o anda Elle gir formunu görebiliyorsa orada kalır.
        string? reportedWarning = null;
        vm.ManualEntry.ManualShipmentPages = _pages;
        vm.ManualEntry.ManualShipmentCompleted = normalAttached =>
        {
            if (_disposed) return;
            if (normalAttached) ManualShipmentSuccess = "Siparişler bağlandı.";
            reportedWarning = vm.ManualEntry.ShipmentWarning;
            var formOpen = _openGelenOdemeler == vm;
            var formVisible = formOpen && _gelenOdemelerDrawer is { IsTop: true }
                && !vm.IsHavalelerActive && _pages?.CurrentKey is null;
            if (!formVisible && reportedWarning is null && vm.ManualEntry.ErrorMessage is { } error)
            {
                reportedWarning = error;
                // Form yeniden öne geldiğinde aynı uyarı ikinci kez görünmesin.
                if (formOpen) vm.ManualEntry.ErrorMessage = null;
            }
            if (reportedWarning is not null) ShowSalesNotice([], [reportedWarning]);
        };
        if (vm.BankTransfers is { } transfers)
        {
            transfers.ShowDetailsAsync = (row, scope, isSelected) => ShowBankTransferDetailsAsync(vm, row, scope, isSelected);
            transfers.SelectionContextChanged += RefreshBankDecisionContext;
            if (transfers.ShippingSteps is { } shipping)
                shipping.ShowStepAsync = (step, scope, isCurrent) =>
                    ShowBankShippingDecisionAsync(vm, transfers, shipping, step, scope, isCurrent);
        }
        vm.Open(_bankStateSource?.CurrentBankState);
        _openGelenOdemeler = vm;
        try
        {
            var completion = _drawers.ShowAsync(DekontEkleViewModel.DrawerTitle, drawer =>
            {
                _gelenOdemelerDrawer = drawer;
                vm.ManualEntry.ManualShipmentOwner = drawer;
                drawer.Closed += OnGelenOdemelerClosed;
                return new GelenOdemelerDrawer(drawer, vm);
            });
            if (!completion.IsCompleted) vm.MarkShown();
            await completion;
        }
        finally
        {
            EndGelenOdemeler();
        }

        if (!_disposed && vm.ManualEntry.ShipmentWarning is { } shipmentWarning && shipmentWarning != reportedWarning)
            ShowSalesNotice([], [shipmentWarning]);
    }

    private void OnGelenOdemelerClosed(Drawer drawer) => EndGelenOdemeler();

    private async Task ShowBankTransferDetailsAsync(GelenOdemelerViewModel owner, BankTransferItem row,
        BankStateObservation scope, Func<bool> isSelected)
    {
        if (_drawers is null || _openBankDecision is not null || _openGelenOdemeler != owner || !isSelected())
            return;

        using var vm = owner.CreateDecision(row, scope, isSelected, id => _ = OpenBankCustomerAsync(id, scope, isSelected));
        if (vm is null || !vm.IsCurrent || owner.BankTransfers is not { } transfers) return;

        bool IsPostOwnerCurrent() => !_disposed
            && vm.PostScope?.MatchesPostScope(_bankStateSource?.GetBankObservation()) == true;
        vm.IsPostOwnerCurrent = IsPostOwnerCurrent;
        vm.IsPostPending = () => _bankPosts.Any(post =>
            post.OpenedItem.Id == row.Id && scope.HasSameScope(post.PostScope));
        vm.PostActivityChanged = started =>
        {
            if (started) _bankPosts.Add(vm);
            else if (_bankPosts.Remove(vm) && _openBankDecision?.OpenedItem.Id == row.Id)
                RefreshBankDecisionContext();
        };

        // Kapanıştan sonra kabuktaki alanlar başka bir havaleye ait olabilir.
        BankTransferDecisionActions? actions = null;
        BankTransferRevertViewModel? revert = null;
        actions = owner.CreateDecisionActions(vm, scope, (id, message) =>
            CompleteAsync(id, message, actions is { ApprovalApplied: true }, afterReversal: false));
        revert = owner.CreateRevertActions(vm, scope, (id, message) =>
            CompleteAsync(id, message, revert is { NeedsShippingRefresh: true }, afterReversal: true));

        async Task CompleteAsync(Guid? removedId, string message, bool refreshShipping, bool afterReversal)
        {
            if (!IsPostOwnerCurrent() || vm.PostScope is not { } sent || _bankStateSource is not { } bankState) return;
            var active = _openGelenOdemeler;
            bool HasResultView() => _openGelenOdemeler == active && active is { IsHavalelerActive: true }
                && sent.HasSameScope(active.BankState)
                && ((_openBankDecision == vm && vm.IsCurrent
                        && (afterReversal ? revert?.ResultMessage : actions?.ResultMessage) == message)
                    || (_gelenOdemelerDrawer is { IsTop: true, Completion.IsCompleted: false } && _pages?.CurrentKey is null));

            // Örtülü bir listedeki tek mesaj, sonraki karar görünmeden üzerine yazılabilir.
            var deliveredToShell = !HasResultView();
            if (deliveredToShell) ShowBankShippingNotice(sent, message);
            if (active is { IsHavalelerActive: true, BankTransfers: { } list }
                && sent.HasSameScope(active.BankState))
            {
                var notice = deliveredToShell ? null : message;
                // Farklı bir sekmede aynı Id artık başka bir kararı temsil edebilir.
                var remove = active == owner && isSelected() ? removedId : null;
                // Geri almadan önce başlamış bir tur geç gelip sayacı sıfırlayabilir.
                if (list.ShippingSteps is not null && (active.BankState!.IsStale
                    || (refreshShipping && (afterReversal || active.BankState.Bank?.ShippingPending == 0))))
                    await list.CompleteDecisionAsync(remove, notice, () => RefreshBankStateAsync(bankState));
                else if (list.ShippingSteps is { HasCard: true } shipping)
                    await Task.WhenAll(list.CompleteDecisionAsync(remove, notice), shipping.RefreshAsync());
                else
                    await list.CompleteDecisionAsync(remove, notice);
                if (HasResultView() && list.DecisionNotice == message) return;
            }
            else if (refreshShipping)
                await RefreshBankStateAsync(bankState);

            if (!deliveredToShell && IsPostOwnerCurrent()) ShowBankShippingNotice(sent, message);
        }

        async Task RefreshBankStateAsync(IBankStateSource bankState)
        {
            try { await bankState.RefreshAsync(); }
            catch (Exception ex)
            {
                _log.LogWarning("Havale için satış durumu yenilenemedi ({ErrorType})", ex.GetType().Name);
            }
        }

        string? readConflict = null;
        if (_bankStateSource is { } source)
            vm.RefreshBankStateAsync = () =>
            {
                readConflict = vm.DecisionBlockReason;
                return RefreshBankStateAsync(source);
            };
        void OnPageRead(BankTransferPage page, BankCountDto counts)
        {
            // Sonucu teslim edilen kararın listeden düşmesi yeni müşteri okuması gerektirmez.
            if (actions?.CanInteract == true) vm.OnPageRead(page, counts);
        }

        _openBankDecision = vm;
        _bankDecisionActions = actions;
        _bankRevertActions = revert;
        transfers.ListReadFailed += vm.OnListReadFailed;
        transfers.PageRead += OnPageRead;
        vm.CustomerPurged += transfers.OnCustomerPurged;
        try
        {
            await _drawers.ShowAsync(revert?.Header ?? "Havale ayrıntısı", drawer =>
            {
                _bankDecisionDrawer = drawer;
                return BankTransferDecisionDrawer.Create(drawer, vm, actions, revert, ShowBankChildAsync);
            });
        }
        finally
        {
            transfers.ListReadFailed -= vm.OnListReadFailed;
            transfers.PageRead -= OnPageRead;
            vm.CustomerPurged -= transfers.OnCustomerPurged;
            actions?.Dispose();
            revert?.Dispose();
            _bankDecisionDrawer = null;
            _openBankDecision = null;
            _bankDecisionActions = null;
            _bankRevertActions = null;
            if (_openGelenOdemeler == owner)
            {
                RefreshBankUi();
                // Sekme açık kaldıysa neden zaten listenin durum satırında görünür.
                if (!_disposed && readConflict is not null && !owner.HasBankTransfers
                    && _bankStateSource?.CurrentBankState is { IsStale: false, Bank.WpfScopeVerified: true } current
                    && scope.HasSameScope(current))
                    ShowBankShippingNotice(current, readConflict);
            }
        }
    }

    private Task OpenBankCustomerAsync(Guid id, BankStateObservation scope, Func<bool> isSelected)
    {
        if (_openBankDecision is not { } decision || _bankDecisionDrawer is not { IsTop: true } drawer
            || _pages?.CurrentKey is not null)
            return Task.CompletedTask;

        bool IsDrawerCurrent() => !_disposed && _openBankDecision == decision
            && _bankDecisionDrawer == drawer && !drawer.Completion.IsCompleted;
        bool IsCurrent() => IsDrawerCurrent() && decision.IsCurrent;
        bool IsCurrentOnWrite(DbWrite write) => IsDrawerCurrent() && isSelected()
            && BankShippingStepsViewModel.IsScopeCurrent(scope, _bankStateSource?.GetCurrentBankState(write));
        if (!IsCurrent()) return Task.CompletedTask;

        var customer = _customerRepo.GetById(id.ToString("N"));
        if (!IsCurrent()) return Task.CompletedTask;
        if (customer is not null)
            return ShowCustomerDetailAsync(customer.Id, IsCurrent, IsCurrentOnWrite);

        return ShowMissingBankCustomerAsync();
    }

    private void EndGelenOdemeler()
    {
        if (_gelenOdemelerDrawer is { } drawer) drawer.Closed -= OnGelenOdemelerClosed;
        _gelenOdemelerDrawer = null;

        var vm = _openGelenOdemeler;
        _openGelenOdemeler = null;
        if (vm?.BankTransfers is { } transfers)
        {
            transfers.ShowDetailsAsync = null;
            transfers.SelectionContextChanged -= RefreshBankDecisionContext;
            if (transfers.ShippingSteps is { } shipping) shipping.ShowStepAsync = null;
        }
        vm?.Close();
        RefreshBankDecisionContext();
    }
}
