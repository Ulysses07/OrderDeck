using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;

namespace OrderDeck.App.Views.Drawers;

public partial class BankTransferDecisionDrawer : UserControl
{
    private readonly Drawer _drawer;
    private readonly BankTransferDecisionViewModel _viewModel;
    private readonly BankTransferDecisionActions? _actions;

    private BankTransferDecisionDrawer(Drawer drawer, BankTransferDecisionViewModel viewModel,
        BankTransferDecisionActions? actions)
    {
        InitializeComponent();
        _drawer = drawer;
        _viewModel = viewModel;
        _actions = actions;
        DataContext = viewModel;
        ConfirmButton.Visibility = ActionPanel.Visibility = actions is null ? Visibility.Collapsed : Visibility.Visible;
        ActionPanel.DataContext = actions;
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
        BankTransferDecisionActions? actions = null) => new(drawer, viewModel, actions);

    private async void OnLoaded(object sender, RoutedEventArgs e) => await _viewModel.InitializeAsync();

    private void OnClosed(Drawer drawer)
    {
        drawer.Closed -= OnClosed;
        Loaded -= OnLoaded;
        _actions?.Dispose();
        _viewModel.Dispose();
    }

    private async void SelectCustomer_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: BankTransferDecisionViewModel.Customer customer })
            await _viewModel.SelectCustomerAsync(customer.Id);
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

    private void Close_OnClick(object sender, RoutedEventArgs e) => _drawer.Close(false);
}
