using System.Windows;
using System.Windows.Controls;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;

namespace OrderDeck.App.Views.Drawers;

/// <summary>"Müşterileri birleştir" onayı (spec 2026-12-21 §9.1). [Birleştir] true, [Vazgeç]/ESC false.</summary>
public partial class MergeConfirmDrawer : UserControl
{
    private readonly Drawer _drawer;

    private MergeConfirmDrawer(Drawer drawer, MergeConfirmViewModel vm)
    {
        InitializeComponent();
        _drawer = drawer;
        DataContext = vm;
        // Varsayılan düğme odakla: kırmızı uyarı varsa Enter Vazgeç demek (IsDefault değil, XAML notu).
        Loaded += (_, _) => (vm.DefaultIsCancel ? CancelButton : ConfirmButton).Focus();
    }

    public static MergeConfirmDrawer Create(Drawer drawer, MergeConfirmViewModel vm) => new(drawer, vm);

    private void OnConfirm(object sender, RoutedEventArgs e) => _drawer.Close(true);

    private void OnCancel(object sender, RoutedEventArgs e) => _drawer.Close(false);
}
