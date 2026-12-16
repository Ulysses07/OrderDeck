using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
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

    internal static void PressEscape(Window window, UIElement source)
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

    internal static void WithShell(Action<Window, DrawerStack, PageStack> check,
        Func<DrawerStack, PageStack, MainShellTestHarness.Harness>? createHarness = null)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            // STA tek başına WPF bağlamını kurmaz. Çekmece kapanınca AsyncRelayCommand
            // CanExecuteChanged bildirimini düğmenin oluşturulduğu iş parçacığına göndermeli.
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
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
                using var harness = createHarness?.Invoke(stack, pages);
                if (harness is not null) shell.DataContext = harness.Vm;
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
    public void SeciciBilgisi_ToplamVeFarkYonunuGosterir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var first = new ShipmentSelectionStream(Guid.NewGuid(), DateTimeOffset.UnixEpoch, false);
            var last = new ShipmentSelectionStream(Guid.NewGuid(), first.StartedAt.AddDays(1), true);
            var older = new ShipmentSelectionOrder(Guid.NewGuid(), 1, first.Id, "tiktok", "A1", 200m);
            var recent = new ShipmentSelectionOrder(Guid.NewGuid(), 2, last.Id, "tiktok", "B1", 500m);
            foreach (var (product, expected) in new[]
            {
                (500m, "Son yayın: 580 ₺, ödemeden 300 ₺ fazla"),
                (200m, "Son yayın: 280 ₺, ödemeyle aynı"),
                (150.5m, "Son yayın: 230,5 ₺, ödemeden 49,5 ₺ az")
            })
            {
                var input = new ShipmentSelectionInput(3, 280m, new(750m, 80m, false),
                    [first, last], [older, recent with { Price = product }],
                    OldestPrefix: new(1, 200m, 80m), LastStream: new(last.Id, product, 80m, 280m - product - 80m));
                var vm = new ShipmentOrderSelectionViewModel(input, [Attach]);
                var stack = new DrawerStack();
                _ = stack.ShowAsync("Kargo", drawer => ShipmentOrderSelectionDrawer.Create(drawer, vm));
                var view = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
                Arrange(view, 400, 650);
                var texts = Descendants<TextBlock>(view).Where(t => t.Visibility == Visibility.Visible)
                    .Select(t => t.Text).ToArray();
                Assert.Contains("En eski siparişler: 280 ₺, ödemeyle aynı", texts);
                Assert.Contains(expected, texts);
                Assert.Contains("canlı, devredilince bağlanır", texts);
                Assert.False(vm.CanSubmit);
                Assert.False(vm.HasReleasePending);
                Assert.All(vm.Groups.SelectMany(g => g.Products), row => Assert.False(row.IsSelected));
                Assert.True(stack.CloseTop());
            }
        });
        Assert.Null(error);
    }

    [Fact]
    public void CanliGrup_DarKabukta_BaslikVeToplamTekSatirdaKalir() =>
        WithShell((window, stack, pages) =>
        {
            var stream = new ShipmentSelectionStream(Guid.NewGuid(),
                new DateTimeOffset(new DateTime(2026, 12, 14, 18, 0, 0, DateTimeKind.Local)), true);
            var orders = Enumerable.Range(1, 12).Select(n => new ShipmentSelectionOrder(
                Guid.NewGuid(), n, stream.Id, "tiktok", $"P{n}", 1000m, Live: true)).ToArray();
            var vm = new ShipmentOrderSelectionViewModel(new(1, 12000m, new(750m, 80m, false),
                [stream], orders), [Attach]);
            _ = stack.ShowAsync("Kargo", drawer => ShipmentOrderSelectionDrawer.Create(drawer, vm));
            var view = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
            ThemeTestHost.Pump();
            window.UpdateLayout();

            Assert.InRange(window.ActualWidth, 959d, 961d);
            Assert.Equal(400d, Assert.Single(Descendants<DrawerHost>(window)).ActualWidth, 1);
            var group = Assert.Single(vm.Groups);
            var texts = Descendants<TextBlock>(view).Where(t => t.IsVisible && t.DataContext == group).ToArray();
            var header = Assert.Single(texts, t => t.Text.Contains("12 ürün · 12.000,00 ₺"));
            var line = new TextBlock
            {
                Style = header.Style, Language = header.Language, Text = header.Text,
                Margin = new Thickness(0), TextWrapping = TextWrapping.NoWrap
            };
            line.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.InRange(header.ActualHeight, line.DesiredSize.Height - 1, line.DesiredSize.Height + 1);
            Assert.True(header.ActualWidth + 1 >= line.DesiredSize.Width);
            Assert.Equal(TextWrapping.NoWrap, header.TextWrapping);
            Assert.Contains(texts, t => t.Text == "canlı, devredilince bağlanır");
            Assert.False(vm.CanSubmit);
            Assert.True(stack.CloseTop());
        });

    [Fact]
    public void ElleGir_CanliYayiniHemenBaglarken_DevirUyarisiGostermez()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var stream = new ShipmentSelectionStream(Guid.NewGuid(), DateTimeOffset.UnixEpoch, true);
            var order = new ShipmentSelectionOrder(Guid.NewGuid(), 1, stream.Id, "tiktok", "A1", 200m,
                Live: true, WaitsForRelease: false);
            var vm = new ShipmentOrderSelectionViewModel(new(null, 200m, new(null, null, false),
                [stream], [order]), [Attach]);
            var stack = new DrawerStack();
            _ = stack.ShowAsync("Kargo", drawer => ShipmentOrderSelectionDrawer.Create(drawer, vm));
            var view = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
            Arrange(view, 400, 650);
            var group = Assert.Single(vm.Groups);
            var labels = Descendants<TextBlock>(view)
                .Where(t => t.Visibility == Visibility.Visible && t.DataContext == group).Select(t => t.Text).ToArray();
            Assert.Contains("Canlı", labels);
            Assert.DoesNotContain(labels, text => text.Contains("devredilince"));
            Click(Find<Button>(view, "SelectAllButton"));
            Assert.True(vm.CanSubmit);
            Assert.False(vm.HasReleasePending);
            Assert.True(stack.CloseTop());
        });
        Assert.Null(error);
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
    public void Baglamadan_kapat_yalniz_son_isaret_kaldirilinca_etkinlesir(bool bank)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var stream = new ShipmentSelectionStream(Guid.NewGuid(), DateTimeOffset.UnixEpoch, false);
            var orders = Enumerable.Range(1, 3).Select(n =>
                new ShipmentSelectionOrder(Guid.NewGuid(), n, stream.Id, "tiktok", null, 100m)).ToArray();
            var vm = new ShipmentOrderSelectionViewModel(
                new(bank ? 1 : null, 300m, new(null, null, false), [stream], orders), [Attach],
                bank ? Close with { Label = "Normal (bağlamadan kapat)" } : Close);
            var stack = new DrawerStack();
            var done = stack.ShowAsync("Kargo", drawer => ShipmentOrderSelectionDrawer.Create(drawer, vm));
            var view = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
            Arrange(view, 400, 500);
            var close = Find<Button>(view, "CloseWithoutAttachButton");
            Assert.True(close.IsEnabled);

            Click(Find<Button>(view, "SelectAllButton"));
            Assert.False(close.IsEnabled);
            Assert.True(ToolTipService.GetShowOnDisabled(close));
            Assert.Equal("Önce işaretleri kaldırın.", close.ToolTip);
            Click(close); // Kuyruktaki tıklama da seçimi atamaz.
            Assert.False(done.IsCompleted);
            Assert.True(vm.AreAllSelected);
            var rows = Assert.Single(vm.Groups).Products;
            rows[0].IsSelected = rows[1].IsSelected = false;
            Assert.False(close.IsEnabled);
            rows[2].IsSelected = false;
            Assert.True(close.IsEnabled);
            Assert.Null(close.ToolTip);
            Click(close);
            Assert.True(done.IsCompletedSuccessfully && done.Result);
            Assert.True(vm.Result!.CloseWithoutAttach);
            Assert.Empty(vm.Result.Orders);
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

    [Theory]
    [InlineData(960, false)]
    [InlineData(960, true)]
    [InlineData(1366, false)]
    [InlineData(1366, true)]
    public void ElleGirVeBankaSecicisi_UzunKodlarinSonunuGosterir(int width, bool bank) =>
        WithShell((window, stack, pages) =>
        {
            window.Width = width;
            window.Height = 768;
            var stream = new ShipmentSelectionStream(Guid.NewGuid(), DateTimeOffset.UnixEpoch, false);
            var orders = new[] { "A", "B" }.Select(suffix => new ShipmentSelectionOrder(
                Guid.NewGuid(), 1, stream.Id, "instagram", new string('M', 63) + suffix, 120m)).ToArray();
            var vm = new ShipmentOrderSelectionViewModel(new(bank ? 1 : null, 240m, new(null, null, false),
                [stream], orders), [Attach], bank ? null : Close);
            _ = stack.ShowAsync("Kargo", drawer => ShipmentOrderSelectionDrawer.Create(drawer, vm));
            var view = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
            ThemeTestHost.Pump();
            window.UpdateLayout();
            var scroll = Find<ScrollViewer>(view, "OrderScroll");
            Assert.Equal(0d, scroll.ScrollableWidth);
            foreach (var order in orders)
            {
                var box = Assert.Single(Descendants<CheckBox>(view), b => b.DataContext is ShipmentOrderSelectionRow r && r.Order == order);
                var row = Assert.IsType<ShipmentOrderSelectionRow>(box.DataContext);
                Assert.Contains(order.Code!, AutomationProperties.GetName(box));
                var labels = Descendants<TextBlock>(view).Where(t => t.IsVisible && ReferenceEquals(t.DataContext, row)).ToArray();
                var code = Assert.Single(labels, t => t.Text == row.OrderLabel);
                var price = Assert.Single(labels, t => t.Text == "120,00 ₺");
                Assert.EndsWith(order.Code!, code.Text);
                Assert.Equal(TextWrapping.Wrap, code.TextWrapping);
                Assert.True(code.ActualHeight > code.FontSize * 2);
                Assert.True(code.TranslatePoint(new Point(code.ActualWidth, 0), price).X <= 1);
                Assert.True(price.TranslatePoint(new Point(price.ActualWidth, 0), scroll).X <= scroll.ViewportWidth + 1);
                code.BringIntoView();
                ThemeTestHost.Pump();
                window.UpdateLayout();
                var point = code.TranslatePoint(new Point(5, code.ActualHeight - 5), view);
                var hit = Assert.IsAssignableFrom<DependencyObject>(view.InputHitTest(point));
                Assert.True(hit == box || box.IsAncestorOf(hit), "Kodun son satırı da kutuya tıklanabilen alandadır.");
            }
            Assert.True(stack.CloseTop());
        });

    [Fact]
    public void SeciciUyarisi_IlkGorunuste_TekCanliBolgeOlayiGonderir() =>
        WithShell((window, stack, pages) =>
        {
            var stream = new ShipmentSelectionStream(Guid.NewGuid(), DateTimeOffset.UnixEpoch, false);
            var live = new ShipmentSelectionOrder(Guid.NewGuid(), 1, stream.Id, "tiktok", "A", 10m, Live: true);
            var unpaid = live with { Id = Guid.NewGuid(), Code = "B", Live = false, UnallocatedRequest = true };
            var vm = new ShipmentOrderSelectionViewModel(new(1, 50m, new(null, null, false), [stream],
                [live, unpaid, unpaid with { Id = Guid.NewGuid(), Code = "C" }]), [Attach]);
            var events = new List<(AutomationPeer Peer, AutomationEvents Kind)>();
            _ = stack.ShowAsync("Kargo", d => new ShipmentOrderSelectionDrawer(d, vm,
                (peer, kind) => events.Add((peer, kind))));
            ThemeTestHost.Pump();
            var rows = Assert.Single(vm.Groups).Products;
            Assert.Empty(events);
            rows[0].IsSelected = true;
            ThemeTestHost.Pump();
            Assert.Single(events);
            rows[1].IsSelected = true;
            ThemeTestHost.Pump();
            rows[2].IsSelected = true;
            rows[1].IsSelected = false;
            ThemeTestHost.Pump();
            Assert.Equal(2, events.Count);
            Assert.Contains("devredilince", events[0].Peer.GetName());
            Assert.Contains("ödeme isteği açık", events[1].Peer.GetName());
            Assert.All(events, entry =>
            {
                Assert.Equal(AutomationEvents.LiveRegionChanged, entry.Kind);
                Assert.Equal(AutomationLiveSetting.Polite, entry.Peer.GetLiveSetting());
            });

            rows[0].IsSelected = false;
            ThemeTestHost.Pump();
            rows[0].IsSelected = true;
            ThemeTestHost.Pump();
            Assert.Equal(3, events.Count);
            _ = stack.ShowAsync("Başka çekmece", _ => new Border());
            rows[0].IsSelected = false;
            ThemeTestHost.Pump();
            rows[0].IsSelected = true;
            ThemeTestHost.Pump();
            Assert.True(stack.CloseTop());
            Assert.True(stack.CloseTop());
            rows[0].IsSelected = false;
            rows[0].IsSelected = true;
            ThemeTestHost.Pump();
            Assert.Equal(3, events.Count);
        });

    [Fact]
    public void SeciciUyarisi_UsteDonunce_YalnizBekleyenVeGorunenUyariyiBirKezDuyurur() =>
        WithShell((window, stack, pages) =>
        {
            var stream = new ShipmentSelectionStream(Guid.NewGuid(), DateTimeOffset.UnixEpoch, false);
            var live = new ShipmentSelectionOrder(Guid.NewGuid(), 1, stream.Id, "tiktok", "A", 10m, Live: true);
            var unpaid = live with { Id = Guid.NewGuid(), Code = "B", Live = false, UnallocatedRequest = true };
            var vm = new ShipmentOrderSelectionViewModel(new(1, 50m, new(null, null, false), [stream], [live, unpaid]), [Attach]);
            var events = new List<(AutomationPeer Peer, AutomationEvents Kind)>();
            _ = stack.ShowAsync("Kargo", d => new ShipmentOrderSelectionDrawer(d, vm,
                (peer, kind) => events.Add((peer, kind))));
            var selector = stack.Top!;
            ThemeTestHost.Pump();
            var rows = Assert.Single(vm.Groups).Products;
            rows[0].IsSelected = true;
            rows[1].IsSelected = true;
            // Loaded öncelikli bildirimlerden önce bağımsız çekmece öne geçer.
            _ = stack.ShowAsync("Bağımsız", _ => new Border());
            ThemeTestHost.Pump();
            Assert.Empty(events);
            rows[1].IsSelected = false;
            ThemeTestHost.Pump();
            Assert.True(stack.CloseTop());
            Assert.Same(selector, stack.Top);
            ThemeTestHost.Pump();
            Assert.Contains("devredilince", Assert.Single(events).Peer.GetName());

            _ = stack.ShowAsync("Bağımsız", _ => new Border());
            rows[1].IsSelected = true;
            ThemeTestHost.Pump();
            Assert.Single(events);
            Assert.True(stack.CloseTop());
            ThemeTestHost.Pump();
            Assert.Equal(2, events.Count);
            Assert.Contains("ödeme isteği açık", events[1].Peer.GetName());
            _ = stack.ShowAsync("Bağımsız", _ => new Border());
            Assert.True(stack.CloseTop());
            ThemeTestHost.Pump();
            Assert.Equal(2, events.Count);
            Assert.All(events, entry => Assert.Equal(AutomationEvents.LiveRegionChanged, entry.Kind));
            Assert.True(stack.CloseTop());
        });

    [Fact]
    public void AcikCekmece_CtrlK_ArkadakiUrunuDegistirmez() =>
        WithShell((window, stack, pages) =>
        {
            var shell = Assert.IsType<MainShellView>(window.Content);
            var vm = Assert.IsType<MainShellViewModel>(shell.DataContext);
            var bar = Assert.Single(Descendants<ActiveProductBar>(shell));
            var code = Find<TextBox>(bar, "CodeBox");
            vm.ActiveCode = "P1";
            ThemeTestHost.Pump();
            var paymentsButton = Assert.Single(Descendants<Button>(shell),
                button => ReferenceEquals(button.Command, vm.OpenDekontEkleCommand));
            Assert.IsType<DispatcherSynchronizationContext>(SynchronizationContext.Current);
            Assert.True(paymentsButton.IsEnabled);
            var opening = vm.OpenDekontEkleCommand.ExecuteAsync(null);
            var owner = Assert.IsType<GelenOdemelerDrawer>(stack.Top!.Content);
            ThemeTestHost.Pump();
            Assert.False(paymentsButton.IsEnabled);
            var form = Assert.IsType<DekontEkleDrawer>(Assert.IsType<TabItem>(owner.FindName("ManualEntryTab")).Content);
            CheckCovered(Descendants<TextBox>(form).First(t => t.IsVisible && t.IsEnabled));
            _ = stack.ShowAsync("Kargo", d => ShipmentOrderSelectionDrawer.Create(d, CreateViewModel(1)));
            ThemeTestHost.Pump();
            CheckCovered(Find<Button>(shell, "SelectAllButton"));
            Assert.True(stack.CloseTop());
            Assert.True(stack.CloseTop());
            // Komutun kapanış bildirimi de gerçek menü düğmesine ulaşmış olmalı.
            Assert.True(WpfWait.Until(() => opening.IsCompleted && paymentsButton.IsEnabled));
            Assert.True(opening.IsCompletedSuccessfully);
            Assert.True(bar.IsEnabled);
            Assert.True(shell.HandleProductShortcut(Key.K, ModifierKeys.Control));
            Assert.Same(code, FocusManager.GetFocusedElement(window));
            Assert.Equal("P1", code.SelectedText);

            void CheckCovered(UIElement input)
            {
                input.Focus();
                Assert.Same(input, FocusManager.GetFocusedElement(window));
                code.Select(0, 0);
                Assert.True(shell.HandleProductShortcut(Key.K, ModifierKeys.Control));
                Assert.Same(input, FocusManager.GetFocusedElement(window));
                Assert.Equal(0, code.SelectionLength);
                Assert.False(bar.IsEnabled);
                Assert.All(Descendants<TextBox>(bar), box => Assert.False(box.IsEnabled));
                Assert.False(Assert.Single(Descendants<PrintQueuePanel>(shell)).IsEnabled);
                Assert.True(Assert.Single(Descendants<PrintSlot>(shell)).IsEnabled);
                Assert.True(Assert.Single(Descendants<ChatPanel>(shell)).IsEnabled);
                Assert.False(code.Focus());
                Assert.Equal("P1", vm.ActiveCode);
                Assert.Equal("P1", code.Text);
            }
        }, (stack, pages) => MainShellTestHarness.Build(drawers: stack, pages: pages));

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

    internal static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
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
