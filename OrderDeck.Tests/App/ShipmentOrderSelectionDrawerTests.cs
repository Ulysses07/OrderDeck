using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;

namespace OrderDeck.Tests.App;

public class ShipmentOrderSelectionDrawerTests
{
    private static readonly ShipmentSelectionDecision Attach = new("normal", "Seçilenleri bağla");
    private static readonly ShipmentSelectionDecision Close = new("normal", "Bağlamadan kapat");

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
