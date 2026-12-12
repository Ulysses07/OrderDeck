using System.Windows;
using System.Windows.Controls;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;

namespace OrderDeck.App.Views.Drawers;

public partial class ShipmentOrderSelectionDrawer : UserControl
{
    private readonly Drawer _drawer;
    private readonly ShipmentOrderSelectionViewModel _viewModel;

    private ShipmentOrderSelectionDrawer(Drawer drawer, ShipmentOrderSelectionViewModel viewModel)
    {
        InitializeComponent();
        _drawer = drawer;
        _viewModel = viewModel;
        DataContext = viewModel;

        // DrawerHost alttaki çekmecelerin fare girdisini keser. Klavye odağı da yalnız üsttekinde kalsın.
        SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(Drawer.IsTop)) { Source = drawer });
    }

    public static ShipmentOrderSelectionDrawer Create(Drawer drawer, ShipmentOrderSelectionViewModel vm) => new(drawer, vm);

    private void ToggleAll_OnClick(object sender, RoutedEventArgs e) => _viewModel.ToggleAll();

    private void ToggleGroup_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ShipmentOrderSelectionGroup group })
            _viewModel.ToggleGroup(group);
    }

    private void Submit_OnClick(object sender, RoutedEventArgs e)
    {
        if (_drawer.IsTop && !_drawer.Completion.IsCompleted &&
            sender is FrameworkElement { DataContext: ShipmentSelectionDecision decision } && _viewModel.TrySubmit(decision))
            _drawer.Close(true);
    }

    private void CloseWithoutAttach_OnClick(object sender, RoutedEventArgs e)
    {
        if (_drawer.IsTop && !_drawer.Completion.IsCompleted && _viewModel.TryCloseWithoutAttach())
            _drawer.Close(true);
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e) => _drawer.Close(false);
}
