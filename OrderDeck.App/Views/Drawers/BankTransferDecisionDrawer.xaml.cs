using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;

namespace OrderDeck.App.Views.Drawers;

public partial class BankTransferDecisionDrawer : UserControl
{
    private readonly Drawer _drawer;
    private readonly BankTransferDecisionViewModel _viewModel;
    private readonly BankTransferDecisionActions? _actions;
    private readonly BankTransferRevertViewModel? _revert;
    private readonly Func<string, Func<Drawer, object>, Task<bool>>? _showChildAsync;
    private Drawer? _searchDrawer;

    private BankTransferDecisionDrawer(Drawer drawer, BankTransferDecisionViewModel viewModel,
        BankTransferDecisionActions? actions, BankTransferRevertViewModel? revert,
        Func<string, Func<Drawer, object>, Task<bool>>? showChildAsync)
    {
        InitializeComponent();
        _drawer = drawer;
        _viewModel = viewModel;
        _actions = actions;
        _revert = revert;
        _showChildAsync = showChildAsync;
        DataContext = viewModel;
        ConfirmButton.Visibility = ActionPanel.Visibility = actions is null ? Visibility.Collapsed : Visibility.Visible;
        ActionPanel.DataContext = actions;
        RevertPanels.Visibility = revert is null ? Visibility.Collapsed : Visibility.Visible;
        RevertPanels.DataContext = revert;
        if (actions is not null)
        {
            ConfirmButton.SetBinding(IsEnabledProperty, new Binding(nameof(BankTransferDecisionActions.CanConfirm))
                { Source = actions });
            if (actions.CanReview)
                DecisionInputs.SetBinding(IsEnabledProperty, new Binding(nameof(BankTransferDecisionActions.CanInteract))
                    { Source = actions });
        }
        Loaded += OnLoaded;
        drawer.Closed += OnClosed;
    }

    public static BankTransferDecisionDrawer Create(Drawer drawer, BankTransferDecisionViewModel viewModel,
        BankTransferDecisionActions? actions = null, BankTransferRevertViewModel? revert = null,
        Func<string, Func<Drawer, object>, Task<bool>>? showChildAsync = null) =>
        new(drawer, viewModel, actions, revert, showChildAsync);

    private async void OnLoaded(object sender, RoutedEventArgs e) => await _viewModel.InitializeAsync();

    private void OnClosed(Drawer drawer)
    {
        drawer.Closed -= OnClosed;
        Loaded -= OnLoaded;
        _actions?.Dispose();
        _revert?.Dispose();
        _viewModel.Dispose();
    }

    private async void SelectCustomer_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: BankTransferDecisionViewModel.Customer customer }
            || (_searchDrawer ?? _drawer) is not { IsTop: true, Completion.IsCompleted: false }
            || _actions is { CanInteract: false } || !_viewModel.CanSearchCustomers)
            return;

        // Kapanış arama sonuçlarını temizlemeden önce seçilen müşteriyi ayrıntıya aktar.
        var selection = _viewModel.SelectCustomerAsync(customer.Id);
        _searchDrawer?.Close(true);
        await selection;
    }

    private async void OpenSearch_OnClick(object sender, RoutedEventArgs e)
    {
        if (_showChildAsync is null || _searchDrawer is not null || !_drawer.IsTop || _drawer.Completion.IsCompleted
            || _actions is { CanInteract: false } || !_viewModel.CanSearchCustomers)
            return;

        await _showChildAsync("Başka müşteri", child =>
        {
            _searchDrawer = child;
            child.Closed += OnSearchClosed;
            return new ContentControl
            {
                Focusable = false,
                Content = _viewModel,
                ContentTemplate = (DataTemplate)Resources["CustomerSearch"]
            };
        });
    }

    private void OnSearchClosed(Drawer child)
    {
        child.Closed -= OnSearchClosed;
        _searchDrawer = null;
        _viewModel.EndCustomerSearch();
    }

    private async void Search_OnClick(object sender, RoutedEventArgs e) => await _viewModel.SearchCustomersAsync();

    private async void Search_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await _viewModel.SearchCustomersAsync();
    }

    private void ClearReceipt_OnClick(object sender, RoutedEventArgs e) => _viewModel.SelectedReceipt = null;

    private void OpenCustomer_OnClick(object sender, RoutedEventArgs e) => _viewModel.OpenLocalCustomer();

    private void OpenRecipientPaysCustomer_OnClick(object sender, RoutedEventArgs e)
    {
        if (_revert?.RecipientPaysCustomerId is { } customerId) _viewModel.OpenLocalCustomer(customerId);
    }

    private async void Confirm_OnClick(object sender, RoutedEventArgs e)
    {
        if (_actions is not null) await _actions.ConfirmAsync();
    }

    private async void Decline_OnClick(object sender, RoutedEventArgs e)
    {
        if (_actions is not null) await _actions.DeclineAsync();
    }

    private async void Dismiss_OnClick(object sender, RoutedEventArgs e)
    {
        if (_actions is not null) await _actions.DismissAsync();
    }

    private async void Restore_OnClick(object sender, RoutedEventArgs e)
    {
        if (_actions is not null) await _actions.RestoreAsync();
    }

    private async void Revert_OnClick(object sender, RoutedEventArgs e)
    {
        if (_revert is not null) await _revert.RevertAsync();
    }

    private async void ReverseAllocation_OnClick(object sender, RoutedEventArgs e)
    {
        if (_revert is not { } revert
            || sender is not FrameworkElement { DataContext: BankTransferRevertViewModel.AllocationEntry entry }
            || !CanInteract())
            return;

        var row = entry.Row;
        if (revert.GetAllocationHint(row) is not null)
        {
            await revert.ReverseAllocationAsync(row);
            return;
        }

        var customerId = _viewModel.SelectedCustomer?.Id;
        var readVersion = _viewModel.RequestReadVersion;
        if (_showChildAsync is null || !revert.CanReverseAllocation(row)
            || !await _showChildAsync(revert.ReverseAllocationLabel, child =>
                MessageDrawer.ForConfirm(child, $"{entry.Display}\n\nSeçilen ödeme tahsisi geri alınsın mı?"))
            || !CanInteract() || !revert.IsCurrent || customerId != _viewModel.SelectedCustomer?.Id)
            return;

        // Liste yenilemesi ek müşteri okuması olmadan da tahsisi kaldırabilir.
        if (readVersion != _viewModel.RequestReadVersion || !revert.CanReverseAllocation(row))
        {
            revert.ReportAllocationRefresh();
            await Dispatcher.InvokeAsync(() =>
            {
                if (_drawer.IsTop && !_drawer.Completion.IsCompleted && RevertResultMessage.IsVisible)
                    RevertResultMessage.BringIntoView();
            }, DispatcherPriority.Loaded);
            return;
        }
        _actions?.RequireNewSelection();
        await revert.ReverseAllocationAsync(row);

        bool CanInteract() => _drawer.IsTop && !_drawer.Completion.IsCompleted
            && _actions is not { CanReview: true, CanInteract: false };
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => _drawer.Close(false);
}
