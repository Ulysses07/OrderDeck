using System.Windows;
using System.Windows.Controls;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;

namespace OrderDeck.App.Views.Drawers;

public partial class ShipmentOrderSelectionDrawer : UserControl
{
    private readonly Drawer _drawer;
    private ShipmentOrderSelectionViewModel _viewModel;
    private TaskCompletionSource? _submitted;
    private bool _lockWhileSending;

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
