using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;

namespace OrderDeck.App.Views.Drawers;

/// <summary>
/// Müşteri kartının "Ürün ekle" çekmecesi (plan 2026-12-18 W06). Arama, satırlar ve kayıt
/// <see cref="OffBroadcastSaleViewModel"/>'da. Kayıt sürerken çekmece kapanmaz; bu çekmecenin satışı yazılınca
/// onaylanarak kapanır. Hata ve "Tekrar dene" satır içinde kalır.
/// </summary>
public partial class OffBroadcastSaleDrawer : UserControl
{
    private readonly Drawer _drawer;
    private readonly OffBroadcastSaleViewModel _viewModel;

    private OffBroadcastSaleDrawer(Drawer drawer, OffBroadcastSaleViewModel viewModel)
    {
        InitializeComponent();
        _drawer = drawer;
        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.PropertyChanged += OnViewModelChanged;
        _viewModel.LabelsAdded += OnLabelsAdded;
        _drawer.Closed += OnClosed;
        Loaded += (_, _) => SearchBox.Focus();
    }

    public static OffBroadcastSaleDrawer Create(Drawer drawer, OffBroadcastSaleViewModel vm) => new(drawer, vm);

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OffBroadcastSaleViewModel.IsSaving))
            _drawer.CanClose = !_viewModel.IsSaving;
    }

    private void OnLabelsAdded(object? sender, EventArgs e)
    {
        if (_viewModel.IsSaved) _drawer.Close(true);
    }

    private void OnClosed(Drawer drawer)
    {
        drawer.Closed -= OnClosed;
        _viewModel.PropertyChanged -= OnViewModelChanged;
        _viewModel.LabelsAdded -= OnLabelsAdded;
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => _drawer.Close(false);
}
