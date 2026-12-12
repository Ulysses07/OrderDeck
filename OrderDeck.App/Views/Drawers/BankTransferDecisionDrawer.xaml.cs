using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;

namespace OrderDeck.App.Views.Drawers;

public partial class BankTransferDecisionDrawer : UserControl
{
    private readonly Drawer _drawer;
    private readonly BankTransferDecisionViewModel _viewModel;
    private readonly Action<BankTransferDecisionViewModel.ConfirmIntent>? _onConfirm;

    private BankTransferDecisionDrawer(Drawer drawer, BankTransferDecisionViewModel viewModel,
        Action<BankTransferDecisionViewModel.ConfirmIntent>? onConfirm)
    {
        InitializeComponent();
        _drawer = drawer;
        _viewModel = viewModel;
        _onConfirm = onConfirm;
        DataContext = viewModel;
        ConfirmButton.Visibility = onConfirm is null ? Visibility.Collapsed : Visibility.Visible;
        Loaded += OnLoaded;
        drawer.Closed += OnClosed;
    }

    public static BankTransferDecisionDrawer Create(Drawer drawer, BankTransferDecisionViewModel viewModel,
        Action<BankTransferDecisionViewModel.ConfirmIntent>? onConfirm = null)
        => new(drawer, viewModel, onConfirm);

    private async void OnLoaded(object sender, RoutedEventArgs e) => await _viewModel.InitializeAsync();

    private void OnClosed(Drawer drawer)
    {
        drawer.Closed -= OnClosed;
        Loaded -= OnLoaded;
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

    private void Confirm_OnClick(object sender, RoutedEventArgs e)
    {
        if (_onConfirm is { } confirm && _viewModel.TryBuildConfirm(Guid.NewGuid(), out var intent) && intent is not null)
            confirm(intent);
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => _drawer.Close(false);
}
