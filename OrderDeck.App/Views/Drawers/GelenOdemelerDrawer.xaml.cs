using System.Windows.Controls;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;

namespace OrderDeck.App.Views.Drawers;

public partial class GelenOdemelerDrawer : UserControl
{
    public GelenOdemelerDrawer(Drawer drawer, GelenOdemelerViewModel vm)
    {
        InitializeComponent();
        ManualEntryTab.Content = new DekontEkleDrawer(drawer, vm.ManualEntry,
            () => ManualEntryTab.IsSelected && !vm.IsHavalelerActive);
        if (vm.BankTransfers is { } transfers)
            BankTransfersContent.Content = new BankTransfersView { DataContext = transfers };
        DataContext = vm;
    }
}
