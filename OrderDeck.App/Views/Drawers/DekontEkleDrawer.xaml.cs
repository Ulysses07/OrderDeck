using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;

namespace OrderDeck.App.Views.Drawers;

/// <summary>
/// "Gelen Ödemeler" formu, çekmece içinde (2026-10-19'a kadar "Yeni Dekont"; eski <c>DekontEkleDialog</c>
/// penceresinin yerini almıştı).
///
/// Pencere sürümünde kaydetme ZİNCİRİ burada, code-behind'daydı:
/// <c>TrySave</c> → (kargo yönergesi modal'ı) → <c>CommitWithDirective</c> →
/// (kargo eşiği modal'ı) → <c>ApplyShipmentDecision</c>. O akış
/// <see cref="DekontEkleViewModel.SaveAsync"/>'e taşındı (spec §9, Faz 2b/4);
/// geriye yalnız "hangi çekmecedeyim" bilgisi kaldı. PDF dosya seçici dekont
/// kaydıyla birlikte kalktı.
/// </summary>
public partial class DekontEkleDrawer : UserControl
{
    private readonly Drawer _drawer;
    private readonly DekontEkleViewModel _vm;
    private readonly Func<bool>? _isTabSelected;

    public DekontEkleDrawer(Drawer drawer, DekontEkleViewModel vm, Func<bool>? isTabSelected = null)
    {
        InitializeComponent();
        _drawer = drawer;
        _vm = vm;
        _isTabSelected = isTabSelected;
        DataContext = vm;
        _drawer.CanClose = vm.CanEdit;
        _vm.PropertyChanged += OnFormChanged;
        _drawer.Closed += OnClosed;
    }

    private void OnFormChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DekontEkleViewModel.CanEdit))
            _drawer.CanClose = _vm.CanEdit;
    }

    private void OnClosed(Drawer drawer)
    {
        drawer.Closed -= OnClosed;
        drawer.PropertyChanged -= OnTopChanged;
        _vm.PropertyChanged -= OnFormChanged;
        // Yığın zorunlu kapansa da gönderilmiş yönerge aynı hesap ve müşteri için tamamlansın.
        if (_vm.CanEdit) _vm.InvalidateManualShipment();
    }

    private bool IsCurrentForm => !_drawer.Completion.IsCompleted && _isTabSelected?.Invoke() != false;

    private void CloseSavedForm()
    {
        if (!IsCurrentForm) return;
        // Alt çekmeceyi kapatmak üstündeki yeni ayrıntıyı da iptal eder.
        if (_drawer.IsTop) _drawer.Close(true);
        else _drawer.PropertyChanged += OnTopChanged;
    }

    private void OnTopChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Drawer.IsTop) || !_drawer.IsTop) return;
        _drawer.PropertyChanged -= OnTopChanged;
        // Yığın üstteki çekmeceyi kaldırmayı bitirdikten sonra sahipliği yeniden denetle.
        Dispatcher.InvokeAsync(CloseSavedForm);
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_drawer.IsTop && IsCurrentForm) _drawer.Close(false);
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (!_drawer.IsTop || !IsCurrentForm) return;
        // false: doğrulama hatası (ErrorMessage bağlı) ya da operatör kargo
        // yönergesinden vazgeçti — çekmece açık kalsın, form düzeltilebilsin.
        // Zincir zaten sürüyorsa (çift tıklama) da false: kapatmayı ilk
        // tıklamanın zinciri yapar.
        if (await _vm.SaveAsync())
        {
            CloseSavedForm();
            return;
        }

        if (_vm.ErrorMessage is null) return;

        // Bildirimden önce hata metninin ve görünürlüğünün bağlardan güncellenmesini bekle.
        await Dispatcher.InvokeAsync(() =>
        {
            if (_drawer.IsTop && IsCurrentForm && SaveError.IsVisible)
                UIElementAutomationPeer.CreatePeerForElement(SaveError)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }, DispatcherPriority.Loaded);
    }
}
