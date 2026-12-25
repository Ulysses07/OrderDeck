using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Core.Customers;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.App;

/// <summary>"Müşterileri birleştir" çekmecesi (spec 2026-12-21 §9.1): tema kaynaklarıyla kurulur; [Birleştir] onaylı,
/// [Vazgeç] iptal kapanır.</summary>
public class MergeConfirmDrawerTests
{
    private static Customer Account(int orders = 0)
        => new(Guid.NewGuid().ToString("N"), "instagram", "u" + Guid.NewGuid().ToString("N")[..10],
            null, null, 1, 1, false, null, null, orders, 0m, null, null, TestPhone.NewE164());

    private static MergeConfirmViewModel Vm()
        => new(new List<(Customer, bool)> { (Account(), false), (Account(), false) });

    private static void Click(MergeConfirmDrawer view, string name)
        => Assert.IsType<Button>(view.FindName(name)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static IEnumerable<T> VisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (var descendant in VisualDescendants<T>(child))
                yield return descendant;
        }
    }

    /// <summary>Çekmeceyi 400 px genişlikte (çekmece genişliği) ekran dışı pencerede kurar, sütun kaplarını döner.</summary>
    private static void WithColumns(MergeConfirmViewModel vm, Action<MergeConfirmDrawer, FrameworkElement[]> assert)
    {
        var stack = new DrawerStack();
        MergeConfirmDrawer? view = null;
        _ = stack.ShowAsync(MergeConfirmViewModel.Title, d => view = MergeConfirmDrawer.Create(d, vm));
        var window = WpfWait.OffScreenWindow(view!, width: 400, height: 700);
        try
        {
            ThemeTestHost.Pump();
            window.UpdateLayout();
            var list = Assert.IsType<ItemsControl>(view!.FindName("ColumnsList"));
            var columns = vm.Columns
                .Select(c => Assert.IsAssignableFrom<FrameworkElement>(list.ItemContainerGenerator.ContainerFromItem(c)))
                .ToArray();
            assert(view, columns);
        }
        finally { window.Close(); }
    }

    [Fact]
    public void Silinmis_hesabin_siparis_sayisi_tire_gorunur()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var vm = new MergeConfirmViewModel(new List<(Customer, bool)>
                { (Account(orders: 3), false), (Account(orders: 4), true) });

            WithColumns(vm, (_, columns) =>
            {
                var purgedTexts = VisualDescendants<TextBlock>(columns[1]).Select(t => t.Text).ToArray();
                Assert.DoesNotContain("4", purgedTexts);
                Assert.Equal(new[]
                {
                    "(silinmiş hesap)", "Ad Soyad", "—", "Telefon", "—", "Adres", "—", "Sipariş sayısı", "—",
                }, purgedTexts);
                Assert.Contains("3", VisualDescendants<TextBlock>(columns[0]).Select(t => t.Text));
            });
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public void Cok_hesapta_bloklar_alt_alta_dikey_kaydirilir_dugmeler_gorunur()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var accounts = Enumerable.Range(0, 6).Select(_ => (Account(), false)).ToList();
            var vm = new MergeConfirmViewModel(accounts);

            WithColumns(vm, (view, columns) =>
            {
                var list = Assert.IsType<ItemsControl>(view.FindName("ColumnsList"));
                var scroller = Assert.IsType<ScrollViewer>(list.Parent);
                Assert.Equal(ScrollBarVisibility.Disabled, scroller.HorizontalScrollBarVisibility);
                Assert.Equal(ScrollBarVisibility.Auto, scroller.VerticalScrollBarVisibility);
                Assert.True(scroller.ExtentHeight > scroller.ViewportHeight,
                    $"6 hesap dikey kaydırılmalı: extent {scroller.ExtentHeight}, viewport {scroller.ViewportHeight}");

                // Bloklar alt alta, hepsi aynı x'te ve kaydırıcının genişliğini aşmıyor (yatay taşma yok).
                var tops = columns.Select(c => c.TranslatePoint(new Point(0, 0), list)).ToArray();
                Assert.All(tops, p => Assert.Equal(0, p.X, precision: 0));
                Assert.True(tops.Zip(tops.Skip(1)).All(t => t.Second.Y > t.First.Y), "bloklar yukarıdan aşağı dizilmeli");
                Assert.All(columns, c => Assert.True(c.ActualWidth <= scroller.ViewportWidth + 0.5,
                    $"blok {c.ActualWidth} > görünür genişlik {scroller.ViewportWidth}"));

                // Etiket sütunu bloklar arasında aynı genişlikte: değerler aynı x'te başlar (SharedSizeGroup).
                var phoneValueX = columns
                    .Select(c => VisualDescendants<TextBlock>(c).SkipWhile(t => t.Text != "Telefon").Skip(1).First())
                    .Select(t => t.TranslatePoint(new Point(0, 0), list).X)
                    .ToArray();
                Assert.All(phoneValueX, x => Assert.Equal(phoneValueX[0], x, precision: 0));

                // Düğmeler çekmecenin içinde kalır.
                var confirm = Assert.IsType<Button>(view.FindName("ConfirmButton"));
                var bottom = confirm.TranslatePoint(new Point(0, confirm.ActualHeight), view).Y;
                Assert.True(bottom <= view.ActualHeight + 0.5, $"Birleştir düğmesi taşıyor: {bottom} > {view.ActualHeight}");
            });
        });
        Assert.True(error is null, error);
    }

    [Theory]
    [InlineData("ConfirmButton", true)]
    [InlineData("CancelButton", false)]
    public void Dugmeler_cekmeceyi_sonucla_kapatir(string button, bool expected)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var stack = new DrawerStack();
            MergeConfirmDrawer? view = null;
            var result = stack.ShowAsync(MergeConfirmViewModel.Title, d => view = MergeConfirmDrawer.Create(d, Vm()));

            Click(view!, button);

            Assert.True(result.IsCompletedSuccessfully);
            Assert.Equal(expected, result.Result);
        });
        Assert.True(error is null, error);
    }
}
