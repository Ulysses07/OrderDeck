using System.Windows.Controls;
using System.Windows.Threading;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Storage.Repositories;

namespace OrderDeck.App.Views.Drawers;

/// <summary>
/// CustomerDetailDialog'un çekmece hâli. DataContext = CustomerDetailViewModel.
///
/// Pencere sürümünün <c>Open(customerId)</c> metodu (Load + "bulunamadı"
/// uyarısı + ShowDialog) buraya taşınmadı: Faz 3'ün ortak kuralı gereği view
/// kendi verisini yüklemiyor. Çağıran <c>vm.Load(id)</c>'yi yapıp false
/// dönerse çekmeceyi hiç açmıyor.
/// </summary>
public partial class CustomerDetailDrawer : UserControl
{
    private CustomerDetailDrawer(CustomerDetailViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        // Kısa özet kadar yer ayır, uzunsa sekmelere en az yarım çekmece bırak.
        DetailBody.SizeChanged += (_, e) => SummaryScroll.MaxHeight = e.NewSize.Height / 2;

        var refresh = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        refresh.Tick += (_, _) => vm.RefreshRecipientPays();
        // "Ürün ekle" kart açıkken her satış turunun bitişinde yeniden okunur; çekmece kalkınca abonelik bırakılır.
        Loaded += (_, _) =>
        {
            vm.RefreshRecipientPays();
            refresh.Start();
            vm.StartSalesStateWatch();
        };
        Unloaded += (_, _) =>
        {
            refresh.Stop();
            vm.StopSalesStateWatch();
        };
    }

    /// <summary>Çekmece fabrikası. <see cref="Services.Drawers.Drawer"/>
    /// parametresi almıyor: bu çekmecenin kendini kapatan bir düğmesi yok,
    /// kapatma şeritte.</summary>
    public static CustomerDetailDrawer Create(CustomerDetailViewModel vm) => new(vm);

    /// <summary>ListBox.SelectedItems bağlanabilir değil (DependencyProperty
    /// değil), o yüzden ViewModel'in koleksiyonuna elle yansıtılıyor. Pencere
    /// sürümünde aynı işi DataGrid yapıyordu.</summary>
    private void OnLabelsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not CustomerDetailViewModel vm) return;
        vm.SelectedLabels.Clear();
        foreach (var item in LabelsList.SelectedItems)
            if (item is CustomerLabelRow row)
                vm.SelectedLabels.Add(row);
    }
}
