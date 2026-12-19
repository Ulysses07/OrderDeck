using System.Windows;
using System.Windows.Controls;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;

namespace OrderDeck.App.Views.Drawers;

/// <summary>
/// "Basılmamış yayın dışı etiketler" (plan 2026-12-18 W04). Liste ve seçim <see cref="OffBroadcastLabelsViewModel"/>'da;
/// "Kuyruğa ekle" en az bir satır eklediyse çekmece kapanır, basım kuyruğun Yazdır'ından yapılır. Kabuk kapatmak
/// isterse (canlı yayın başladı; <see cref="OffBroadcastLabelsViewModel.CloseRequested"/>) çekmece kapanır.
/// </summary>
public partial class OffBroadcastLabelsDrawer : UserControl
{
    private readonly Drawer _drawer;
    private readonly OffBroadcastLabelsViewModel _viewModel;

    private OffBroadcastLabelsDrawer(Drawer drawer, OffBroadcastLabelsViewModel viewModel)
    {
        InitializeComponent();
        _drawer = drawer;
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.CloseRequested += (_, _) => _drawer.Close(false);
    }

    public static OffBroadcastLabelsDrawer Create(Drawer drawer, OffBroadcastLabelsViewModel vm) => new(drawer, vm);

    private void ToggleAll_OnClick(object sender, RoutedEventArgs e) => _viewModel.ToggleAll();

    private void AddToQueue_OnClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.AddToQueue() > 0) _drawer.Close(true);
    }

    private void Close_OnClick(object sender, RoutedEventArgs e) => _drawer.Close(false);
}
