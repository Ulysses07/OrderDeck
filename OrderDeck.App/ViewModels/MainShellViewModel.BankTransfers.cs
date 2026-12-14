using CommunityToolkit.Mvvm.ComponentModel;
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
    private readonly List<Drawer> _bankCustomerDrawers = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingBankPayments), nameof(GelenOdemelerTooltip))]
    private long _pendingBankPaymentCount;

    public bool HasPendingBankPayments => PendingBankPaymentCount > 0;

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
        var state = _bankStateSource.CurrentBankState;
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

        var vm = _gelenOdemelerFactory();
        // Kısmi sonucu formun kapanmasını beklemeden göster. Satır içi hata
        // yalnız operatör o anda Elle gir formunu görebiliyorsa orada kalır.
        string? reportedWarning = null;
        vm.ManualEntry.ManualShipmentPages = _pages;
        vm.ManualEntry.ManualShipmentCompleted = () =>
        {
            if (_disposed) return;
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

        Task CompleteAsync(Guid? removedId, string message, bool mayOpenShippingStep, bool afterReversal = false)
        {
            if (!isSelected()) return Task.CompletedTask;
            // Geri almadan önce başlamış bir tur geç gelip sayacı sıfırlayabilir.
            // Sayaç pozitifken de yeni tur iste. TourOnceAsync önceki turun bitmesini bekler.
            if (mayOpenShippingStep && transfers.ShippingSteps is not null
                && owner.IsHavalelerActive
                && _bankStateSource is { CurrentBankState: { Bank: { } bank } current } bankState
                && (afterReversal || bank.ShippingPending == 0)
                && BankShippingStepsViewModel.IsScopeCurrent(scope, current))
                return transfers.CompleteDecisionAsync(removedId, message, () => RefreshBankStateAsync(bankState));
            if (transfers.ShippingSteps is { HasCard: true } shipping)
                return Task.WhenAll(transfers.CompleteDecisionAsync(removedId, message), shipping.RefreshAsync());
            return transfers.CompleteDecisionAsync(removedId, message);
        }

        async Task CompleteReversalAsync(Guid? removedId, string message)
        {
            var refreshShipping = _bankRevertActions is { NeedsShippingRefresh: true };
            await CompleteAsync(removedId, message, refreshShipping, afterReversal: true);

            // Başarısız satış turu gözlemi temizleyip hem ayrıntıyı hem listeyi kapatabilir.
            if (!refreshShipping || _disposed) return;
            if (_openBankDecision == vm && vm.IsCurrent && _bankRevertActions?.ResultMessage == message) return;
            if (_openGelenOdemeler == owner && owner.IsHavalelerActive && transfers.DecisionNotice == message) return;
            if (_bankStateSource?.IsBankPostIdentityCurrent(scope) == true)
                ShowBankShippingNotice(scope, message);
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
        using var actions = owner.CreateDecisionActions(vm, scope, (id, message) =>
            CompleteAsync(id, message, _bankDecisionActions is { ApprovalApplied: true }));
        using var revert = owner.CreateRevertActions(vm, scope, CompleteReversalAsync);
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
            _bankDecisionDrawer = null;
            _openBankDecision = null;
            _bankDecisionActions = null;
            _bankRevertActions = null;
            if (_openGelenOdemeler == owner)
            {
                RefreshBankUi();
                // Sekme açık kaldıysa neden zaten listenin durum satırında görünür.
                if (!_disposed && readConflict is not null && !owner.HasBankTransfers
                    && _bankStateSource?.IsBankPostIdentityCurrent(scope) == true)
                    ShowBankShippingNotice(scope, readConflict);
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
