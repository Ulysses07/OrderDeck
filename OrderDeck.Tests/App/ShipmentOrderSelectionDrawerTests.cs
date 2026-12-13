using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.App;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Gates;
using OrderDeck.App.Services.Pages;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views;
using OrderDeck.App.Views.Drawers;
using OrderDeck.App.Views.Shell;
using OrderDeck.Licensing.Services;
using WpfApp = OrderDeck.App.App;

namespace OrderDeck.Tests.App;

public class ShipmentOrderSelectionDrawerTests
{
    private static readonly ShipmentSelectionDecision Attach = new("normal", "Seçilenleri bağla");
    private static readonly ShipmentSelectionDecision Close = new("normal", "Bağlamadan kapat");

    [Fact]
    public void Dar_kabukta_Tab_ve_Shift_Tab_alt_cekmecenin_uzerinden_atlar_Esc_yalniz_usttekini_kapatir() =>
        WithShell((window, stack, _) =>
        {
            var shell = Assert.IsType<MainShellView>(window.Content);
            var host = Assert.Single(Descendants<DrawerHost>(shell));
            var lowerInput = new TextBox();
            var lowerResult = stack.ShowAsync("Elle gir", _ => lowerInput);
            var lower = stack.Top!;
            ThemeTestHost.Pump();
            window.UpdateLayout();
            Assert.InRange(shell.ActualWidth, 959d, 961d);
            Assert.Equal(400d, host.ActualWidth, 1);

            var vm = CreateViewModel(orderCount: 1);
            var upperResult = stack.ShowAsync("Kargo", drawer => ShipmentOrderSelectionDrawer.Create(drawer, vm));
            var selector = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
            ThemeTestHost.Pump();
            window.UpdateLayout();

            var drawers = Descendants<ItemsControl>(host).First();
            var lowerContainer = Assert.IsAssignableFrom<Visual>(drawers.ItemContainerGenerator.ContainerFromItem(lower));
            Assert.True(lowerContainer.IsAncestorOf(lowerInput));
            var selectAll = Find<Button>(selector, "SelectAllButton");
            var tabStops = TraverseTabStops(window, selectAll, FocusNavigationDirection.Next);
            var shiftTabStops = TraverseTabStops(window, selectAll, FocusNavigationDirection.Previous);
            var tabReachesLower = tabStops.Any(lowerContainer.IsAncestorOf);
            var shiftTabReachesLower = shiftTabStops.Any(lowerContainer.IsAncestorOf);

            PressEscape(window, selectAll);
            Assert.True(upperResult.IsCompletedSuccessfully);
            Assert.False(upperResult.Result);
            Assert.Null(vm.Result);
            Assert.False(lowerResult.IsCompleted);
            Assert.Same(lower, Assert.Single(stack.Items));
            ThemeTestHost.Pump();
            lowerInput.Focus();
            Assert.Same(lowerInput, FocusManager.GetFocusedElement(window));

            Assert.NotEmpty(tabStops);
            Assert.NotEmpty(shiftTabStops);
            Assert.False(tabReachesLower || shiftTabReachesLower,
                $"Alt çekmece odak aldı (Tab: {tabReachesLower}, Shift+Tab: {shiftTabReachesLower}).");
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Esc_yalniz_kilitli_cekmecenin_onundeki_sayfadan_geri_doner(bool locked) =>
        WithShell((window, stack, pages) =>
        {
            var input = new TextBox();
            var result = stack.ShowAsync("Elle gir", _ => input);
            var drawer = stack.Top!;
            drawer.CanClose = !locked;
            var pageInput = new TextBox();
            var page = pages.ShowAsync("history", "Yayın Geçmişi", _ => pageInput);
            ThemeTestHost.Pump();
            window.UpdateLayout();
            Assert.True(pageInput.IsVisible);

            PressEscape(window, pageInput);
            if (!locked)
            {
                Assert.True(result.IsCompletedSuccessfully);
                Assert.False(result.Result);
                Assert.False(page.IsCompleted);
                return;
            }

            Assert.True(page.IsCompletedSuccessfully);
            Assert.False(pages.IsOpen);
            Assert.Same(drawer, Assert.Single(stack.Items));
            Assert.False(result.IsCompleted);

            // Sayfa kalmadığında kilitli çekmece Esc'i tüketmeye devam eder.
            ThemeTestHost.Pump();
            PressEscape(window, input);
            Assert.Same(drawer, Assert.Single(stack.Items));
            Assert.False(result.IsCompleted);
        });

    private static void PressEscape(Window window, UIElement source)
    {
        source.Focus();
        Assert.Same(source, FocusManager.GetFocusedElement(window));
        var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(source)!, 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
            Source = source,
        };
        InputManager.Current.ProcessInput(escape);
        Assert.True(escape.Handled);
    }

    private static void WithShell(Action<Window, DrawerStack, PageStack> check)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var shell = new MainShellView();
            var stack = new DrawerStack();
            var pages = new PageStack();

            // Gerçek kabuğun Loaded ve Esc işleyicileri App.Host üzerinden çalışır.
            // Uygulama açılışını ve lisans akışını başlatmadan bu iki yolu besle.
            using var services = new ServiceCollection()
                .AddSingleton(stack)
                .AddSingleton(pages)
                .AddSingleton<AppGateStack>()
                .AddSingleton((LicenseService)RuntimeHelpers.GetUninitializedObject(typeof(LicenseService)))
                .BuildServiceProvider();
            var testHost = (AppHost)RuntimeHelpers.GetUninitializedObject(typeof(AppHost));
            typeof(AppHost).GetField("<Services>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(testHost, services);
            var hostProperty = typeof(WpfApp).GetProperty(nameof(WpfApp.Host))!;
            var previousHost = WpfApp.Host;
            Window? window = null;
            try
            {
                hostProperty.SetValue(null, testHost);
                window = new Window
                {
                    Content = shell, Width = 960, Height = 720, Left = -10000, Top = -10000,
                    ShowInTaskbar = false, ShowActivated = false,
                    WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                };
                window.Show();
                var host = Assert.Single(Descendants<DrawerHost>(shell));
                host.DataContext = stack;
                Assert.Single(Descendants<PageHost>(shell)).DataContext = pages;
                check(window, stack, pages);
            }
            finally
            {
                try { window?.Close(); }
                finally { hostProperty.SetValue(null, previousHost); }
            }
        });

        Assert.True(error is null, error);
    }

    [Fact]
    public void Odenmis_blokeli_siparis_tek_salt_okunur_satirda_iki_bilgiyi_gosterir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var stream = new ShipmentSelectionStream(Guid.NewGuid(), DateTimeOffset.UnixEpoch, false);
            var product = new ShipmentSelectionOrder(Guid.NewGuid(), 1, stream.Id, "tiktok", "P1", 125m);
            const string blockedReason = "Bu satırın kargo adımı ayrı";
            var blocked = new ShipmentSelectionOrder(Guid.NewGuid(), 2, stream.Id, "tiktok", "P2", 200m,
                PaidRequest: true, Blocked: true, BlockedReason: blockedReason);
            var vm = new ShipmentOrderSelectionViewModel(
                new(null, 500m, new(null, null, false), [stream], [product, blocked, blocked],
                    new("request", [blocked.Id])), [Attach]);
            var stack = new DrawerStack();
            var done = stack.ShowAsync("Kargo", drawer => ShipmentOrderSelectionDrawer.Create(drawer, vm));
            var view = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
            var window = WpfWait.OffScreenWindow(view, 400, 600);
            try
            {
                ThemeTestHost.Pump();
                window.UpdateLayout();
                var checkBox = Assert.Single(Descendants<CheckBox>(view), check => check.IsVisible &&
                    check.DataContext is ShipmentOrderSelectionRow row && row.Order.Id == blocked.Id);
                Assert.False(checkBox.IsEnabled);
                Assert.False(checkBox.IsChecked == true);

                var group = Assert.Single(vm.Groups);
                Assert.Equal(1, group.ProductCount);
                Assert.Equal(125m, group.ProductTotal);
                Click(Find<Button>(view, "SelectAllButton"));
                Assert.False(checkBox.IsChecked == true);
                Assert.Equal(125m, vm.ProductTotal);

                var rowLabels = Descendants<TextBlock>(view)
                    .Where(label => label.IsVisible && ReferenceEquals(label.DataContext, checkBox.DataContext))
                    .Select(label => label.Text)
                    .ToArray();
                Assert.Contains(rowLabels, label => label.Contains(blockedReason, StringComparison.Ordinal));

                Click(Assert.Single(Descendants<Button>(view), button => Equals(button.DataContext, Attach)));
                Assert.True(done.IsCompletedSuccessfully && done.Result);
                Assert.Equal(new ShipmentSelectionOrderToken(product.Id, product.Version), Assert.Single(vm.Result!.Orders));
                Assert.Contains(rowLabels, label => label.Contains("ödenmiş", StringComparison.OrdinalIgnoreCase) ||
                    label.Contains("ödendi", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(error is null, error);
    }

    [Fact]
    public void Dar_cekmece_kayarken_ozet_ve_tuslar_yerinde_kalir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var vm = CreateViewModel(orderCount: 60);
            var stack = new DrawerStack();
            var done = stack.ShowAsync("Kargo", drawer => ShipmentOrderSelectionDrawer.Create(drawer, vm));
            var view = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
            const double width = 400; // 960 piksel kabuğun da sağ çekmece sütunu.
            const double height = 500;
            Arrange(view, width, height);

            var scroll = Find<ScrollViewer>(view, "OrderScroll");
            var footer = Find<Border>(view, "SelectionFooter");
            var action = Assert.Single(Descendants<Button>(footer), button => Equals(button.DataContext, Attach));
            var selectAll = Find<Button>(view, "SelectAllButton");
            Assert.False(action.IsEnabled);
            Assert.True(scroll.ScrollableHeight > 0);
            Assert.Equal(0d, scroll.ScrollableWidth);
            var origin = footer.TranslatePoint(new Point(0, 0), view);
            Assert.Equal(height, origin.Y + footer.ActualHeight, 1);

            Click(selectAll);
            Assert.True(action.IsEnabled);
            scroll.ScrollToEnd();
            Arrange(view, width, height);
            Assert.True(scroll.VerticalOffset > 0);
            Assert.Equal(origin, footer.TranslatePoint(new Point(0, 0), view));

            Click(action);
            Assert.True(done.IsCompletedSuccessfully && done.Result);
            Assert.False(vm.Result!.CloseWithoutAttach);
            Assert.Equal(60, vm.Result.Orders.Count);
        });

        Assert.True(error is null, error);
    }

    [Fact]
    public void Espas_siparisi_secer_Esc_icin_kullanilan_yigin_kapatmasi_formu_acik_tutar()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var stack = new DrawerStack();
            var parent = stack.ShowAsync("Elle gir", drawer => new Border());
            var vm = CreateViewModel(orderCount: 1);
            var done = stack.ShowAsync("Kargo", drawer => ShipmentOrderSelectionDrawer.Create(drawer, vm));
            var view = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
            var window = new Window
            {
                Content = view, Width = 400, Height = 500, Left = -10000, Top = -10000,
                ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None,
            };
            window.Show();
            try
            {
                ThemeTestHost.Pump();
                var selectAll = Find<Button>(view, "SelectAllButton");
                var group = Find<Button>(view, "SelectGroupButton");
                var order = Assert.Single(Descendants<CheckBox>(view));
                selectAll.Focus();
                Assert.True(selectAll.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)), "Genel düğmeden Tab ile ilerlenir.");
                Assert.Same(group, FocusManager.GetFocusedElement(window));
                Assert.True(group.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)), "Yayın düğmesinden Tab ile ilerlenir.");
                Assert.Same(order, FocusManager.GetFocusedElement(window));

                var source = PresentationSource.FromVisual(order)!;
                foreach (var routedEvent in new[] { Keyboard.KeyDownEvent, Keyboard.KeyUpEvent })
                    InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Space)
                    {
                        RoutedEvent = routedEvent,
                        Source = order,
                    });
                Assert.True(vm.CanSubmit, "Espas siparişi işaretler.");

                Assert.True(stack.CloseTop());
                Assert.True(done.IsCompletedSuccessfully);
                Assert.False(done.Result);
                Assert.Null(vm.Result);
                Assert.False(parent.IsCompleted);
                Assert.Equal("Elle gir", stack.Top!.Title);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(error is null, error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Baglamadan_kapat_vazgecten_farkli_sonuc_verir(bool closeWithoutAttach)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var vm = CreateViewModel(orderCount: 0);
            var stack = new DrawerStack();
            var done = stack.ShowAsync("Kargo", drawer => ShipmentOrderSelectionDrawer.Create(drawer, vm));
            var view = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
            Arrange(view, 400, 500);
            var close = Find<Button>(view, "CloseWithoutAttachButton");
            var cancel = Find<Button>(view, "CancelButton");
            Assert.True(close.IsEnabled);

            Click(closeWithoutAttach ? close : cancel);

            Assert.True(done.IsCompletedSuccessfully);
            Assert.Equal(closeWithoutAttach, done.Result);
            if (closeWithoutAttach)
                Assert.Empty(Assert.IsType<ShipmentSelectionResult>(vm.Result).Orders);
            else
                Assert.Null(vm.Result);
        });

        Assert.True(error is null, error);
    }

    private static ShipmentOrderSelectionViewModel CreateViewModel(int orderCount)
    {
        var stream = new ShipmentSelectionStream(Guid.NewGuid(), DateTimeOffset.UnixEpoch, false);
        var orders = Enumerable.Range(1, orderCount)
            .Select(n => new ShipmentSelectionOrder(Guid.NewGuid(), n, stream.Id, "tiktok", $"P{n}", 100m)).ToArray();
        return new ShipmentOrderSelectionViewModel(new(null, 500m, new(1000m, 80m, false), [stream], orders), [Attach], Close);
    }

    private static void Arrange(FrameworkElement view, double width, double height)
    {
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        ThemeTestHost.Pump();
        view.UpdateLayout();
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));

    private static HashSet<UIElement> TraverseTabStops(Window window, UIElement start, FocusNavigationDirection direction)
    {
        start.Focus();
        Assert.Same(start, FocusManager.GetFocusedElement(window));

        // Kabuğun sekme sırası değişebilir. WPF'in dolaşımı sona erdirmesini veya bir durağa dönmesini bekle.
        var visited = new HashSet<UIElement> { start };
        var current = start;
        while (current.MoveFocus(new TraversalRequest(direction)))
        {
            var next = Assert.IsAssignableFrom<UIElement>(FocusManager.GetFocusedElement(window));
            if (!visited.Add(next)) break;
            current = next;
        }

        visited.Remove(start);
        return visited;
    }

    private static T Find<T>(DependencyObject root, string name) where T : FrameworkElement =>
        Assert.Single(Descendants<T>(root), element => element.Name == name);

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T element)
                yield return element;
            foreach (var descendant in Descendants<T>(child))
                yield return descendant;
        }
    }
}
