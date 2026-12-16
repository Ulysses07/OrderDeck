using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;

namespace OrderDeck.App.Views.Drawers;

public partial class ShipmentOrderSelectionDrawer : UserControl
{
    private readonly Drawer _drawer;
    private readonly Action<AutomationPeer, AutomationEvents> _raiseAutomationEvent;
    private readonly HashSet<TextBlock> _pendingWarnings = [];
    private ShipmentOrderSelectionViewModel _viewModel;
    private TaskCompletionSource? _submitted;
    private bool _lockWhileSending;

    internal ShipmentOrderSelectionDrawer(Drawer drawer, ShipmentOrderSelectionViewModel viewModel,
        Action<AutomationPeer, AutomationEvents>? raiseAutomationEvent = null)
    {
        InitializeComponent();
        _drawer = drawer;
        _viewModel = viewModel;
        _raiseAutomationEvent = raiseAutomationEvent ?? ((peer, kind) => peer.RaiseAutomationEvent(kind));
        ReleaseWarning.IsVisibleChanged += OnWarningVisibilityChanged;
        RequestWarning.IsVisibleChanged += OnWarningVisibilityChanged;
        drawer.PropertyChanged += OnDrawerPropertyChanged;
        drawer.Closed += OnClosed;
        DataContext = viewModel;

        // DrawerHost alttaki çekmecelerin fare girdisini keser. Klavye odağı da yalnız üsttekinde kalsın.
        SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(Drawer.IsTop)) { Source = drawer });
    }

    public static ShipmentOrderSelectionDrawer Create(Drawer drawer, ShipmentOrderSelectionViewModel vm) => new(drawer, vm);

    private void OnWarningVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBlock warning) return;
        if (!warning.IsVisible)
        {
            _pendingWarnings.Remove(warning);
            return;
        }
        if (_drawer.Completion.IsCompleted || !_pendingWarnings.Add(warning)) return;
        if (_drawer.IsTop) QueueWarning(warning);
    }

    private void OnDrawerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Seçici örtülünce Visibility değişmez. Dönüşte yalnız bekleyenleri duyur.
        if (e.PropertyName != nameof(Drawer.IsTop) || !_drawer.IsTop || _drawer.Completion.IsCompleted) return;
        foreach (var warning in _pendingWarnings) QueueWarning(warning);
    }

    private void QueueWarning(TextBlock warning)
    {
        // Aynı yerleşim turunda değişen bağlar tamamlanınca yalnız hâlâ görünen uyarıyı duyur.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_drawer.IsTop && !_drawer.Completion.IsCompleted && warning.IsVisible
                && UIElementAutomationPeer.CreatePeerForElement(warning) is { } peer && _pendingWarnings.Remove(warning))
                _raiseAutomationEvent(peer, AutomationEvents.LiveRegionChanged);
        }, DispatcherPriority.Loaded);
    }

    private void OnClosed(Drawer drawer)
    {
        drawer.Closed -= OnClosed;
        drawer.PropertyChanged -= OnDrawerPropertyChanged;
        ReleaseWarning.IsVisibleChanged -= OnWarningVisibilityChanged;
        RequestWarning.IsVisibleChanged -= OnWarningVisibilityChanged;
        _pendingWarnings.Clear();
    }

    // Aynı çekmece birden çok açık onay alabilir. Her onay yalnız o anda görünen
    // listenin sonucunu verir. Bayat yanıtta eski sonuç ve işaretler taşınmaz.
    internal sealed class Session(IDrawerService drawers, Action<Drawer?> setActive, bool lockWhileSending = true) : IDisposable
    {
        private ShipmentOrderSelectionDrawer? _view;
        private Task<bool>? _closed;

        public bool IsClosed => _closed?.IsCompleted == true;

        // Henüz onaylanmamış listeyi aynı çekmecede değiştir. Bekleyen onay yeni listeye aittir.
        public bool Refresh(ShipmentOrderSelectionViewModel vm)
        {
            if (IsClosed || _view?._submitted is not { Task.IsCompleted: false }) return false;
            _view._viewModel = vm;
            _view.DataContext = vm;
            _view.OrderScroll.ScrollToTop();
            return true;
        }

        public async Task<ShipmentSelectionResult?> ChooseAsync(ShipmentOrderSelectionViewModel vm)
        {
            var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_closed is null)
            {
                _closed = drawers.ShowAsync("Ödenen siparişleri seç", drawer =>
                {
                    setActive(drawer);
                    return _view = new ShipmentOrderSelectionDrawer(drawer, vm)
                    {
                        _submitted = submitted,
                        _lockWhileSending = lockWhileSending,
                    };
                });
            }
            else
            {
                if (_closed.IsCompleted || _view is null) return null;
                _view._submitted = submitted;
                Refresh(vm);
                _view.SetSending(false);
            }

            await Task.WhenAny(_closed, submitted.Task);
            if (_closed.IsCompleted && !await _closed) return null;
            return _view?._viewModel.Result;
        }

        // 401'den sonra tekrar gönderilmediyse işaretleri göster, yalnız vazgeçmeye izin ver.
        public async Task<bool> WaitForObservationAsync(Task observed)
        {
            if (_view is null || _closed is null || _closed.IsCompleted) return false;
            _view._viewModel.WaitForObservation();
            _view._drawer.CanClose = true;
            _view.SelectionBody.IsEnabled = true;
            var previous = _view.SavingNotice.Text;
            _view.SavingNotice.Text = "Siparişler gönderilmedi. Bağlantı doğrulanıyor.";
            await Task.WhenAny(_closed, observed);
            _view.SavingNotice.Text = previous;
            return !_closed.IsCompleted;
        }

        public void Dispose()
        {
            if (_view is null) return;
            setActive(null);
            if (_closed is { IsCompleted: false }) _view._drawer.Finish(_view._viewModel.Result is not null);
        }
    }

    private void SetSending(bool sending)
    {
        _drawer.CanClose = !sending || !_lockWhileSending;
        SelectionBody.IsEnabled = _drawer.CanClose;
        OrderScroll.IsEnabled = !sending;
        CloseWithoutAttachButton.IsEnabled = !sending;
        SavingNotice.Visibility = sending ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Confirm()
    {
        if (_submitted is null)
        {
            _drawer.Close(true);
            return;
        }

        SetSending(true);
        _submitted.TrySetResult();
    }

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
            Confirm();
    }

    private void CloseWithoutAttach_OnClick(object sender, RoutedEventArgs e)
    {
        if (_drawer.IsTop && !_drawer.Completion.IsCompleted && _viewModel.TryCloseWithoutAttach())
            Confirm();
    }

    private void Cancel_OnClick(object sender, RoutedEventArgs e) => _drawer.Close(false);
}
