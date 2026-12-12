using CommunityToolkit.Mvvm.ComponentModel;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.Views.Drawers;

namespace OrderDeck.App.ViewModels;

public sealed partial class MainShellViewModel
{
    private readonly IBankStateSource? _bankStateSource;
    private GelenOdemelerViewModel? _openGelenOdemeler;
    private Drawer? _gelenOdemelerDrawer;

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

        // Olay sıra beklerken hesap, lisans ya da kopya değişmiş olabilir.
        var state = _bankStateSource.CurrentBankState;
        PendingBankPaymentCount = state?.Bank is { WpfScopeVerified: true } bank
            ? (long)bank.Awaiting + bank.ShippingPending
            : 0;
        _openGelenOdemeler?.UpdateBankState(state);
    }

    private async Task OpenDekontEkleAsync()
    {
        if (_drawers is null || _gelenOdemelerFactory is null || _disposed) return;

        var vm = _gelenOdemelerFactory();
        vm.Open(_bankStateSource?.CurrentBankState);
        _openGelenOdemeler = vm;
        try
        {
            var completion = _drawers.ShowAsync(DekontEkleViewModel.DrawerTitle, drawer =>
            {
                _gelenOdemelerDrawer = drawer;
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

        if (!_disposed && vm.ManualEntry.ShipmentWarning is { } shipmentWarning)
            ShowSalesNotice([], [shipmentWarning]);
    }

    private void OnGelenOdemelerClosed(Drawer drawer) => EndGelenOdemeler();

    private void EndGelenOdemeler()
    {
        if (_gelenOdemelerDrawer is { } drawer) drawer.Closed -= OnGelenOdemelerClosed;
        _gelenOdemelerDrawer = null;

        var vm = _openGelenOdemeler;
        _openGelenOdemeler = null;
        vm?.Close();
    }
}
