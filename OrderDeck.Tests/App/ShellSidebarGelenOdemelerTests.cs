using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Shapes;
using OrderDeck.App.Views;
using OrderDeck.App.Views.Shell;

namespace OrderDeck.Tests.App;

/// <summary>
/// Sol menüde ödeme çekmecesinin satırı "Gelen Ödemeler" (2026-10-19'a kadar "Yeni Dekont"). Komut değişmedi
/// (<c>OpenDekontEkleCommand</c>); metin, ipucu ve açılan çekmecenin başlığı yeni ad.
/// </summary>
public class ShellSidebarGelenOdemelerTests
{
    [Fact]
    public void Odeme_cekmecesinin_menu_satiri_Gelen_Odemeler_der()
    {
        string? label = null, toolTip = null;
        var labels = new List<string>();
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var sidebar = new ShellSidebar();
            var button = Descendants(sidebar).OfType<Button>().Single(b =>
                BindingOperations.GetBinding(b, System.Windows.Controls.Primitives.ButtonBase.CommandProperty)?.Path.Path
                    == "OpenDekontEkleCommand");
            toolTip = button.ToolTip as string;
            label = Assert.IsType<TextBlock>(sidebar.FindName("GelenOdemelerLabel")).Text;
            Assert.Contains(Descendants(button), element => ReferenceEquals(element, sidebar.FindName("GelenOdemelerLabel")));
            labels.AddRange(Descendants(sidebar).OfType<TextBlock>().Select(t => t.Text ?? ""));
        });

        Assert.Null(error);
        Assert.Equal("Gelen Ödemeler", label);
        Assert.Equal("Gelen Ödemeler", toolTip);
        Assert.DoesNotContain("Yeni Dekont", labels);
        Assert.Equal(OrderDeck.App.ViewModels.DekontEkleViewModel.DrawerTitle, label);
    }

    [Fact]
    public void Geniste_uc_gosterir_960_DIPte_nokta_ve_ipucunda_uc_gosterir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var source = new TestBankStateSource();
            using var harness = MainShellTestHarness.Build(bankStateSource: source);
            var shell = new MainShellView { DataContext = harness.Vm };
            var sidebar = Descendants(shell).OfType<ShellSidebar>().Single();
            var number = Assert.IsType<Border>(sidebar.FindName("GelenOdemelerCount"));
            var dot = Assert.IsType<Ellipse>(sidebar.FindName("GelenOdemelerDot"));

            ArrangeAtWidth(1440);
            var button = Descendants(sidebar).OfType<Button>().Single(b =>
                ReferenceEquals(b.Command, harness.Vm.OpenDekontEkleCommand));
            Assert.False(harness.Vm.IsCompact);
            Assert.Equal(Visibility.Collapsed, number.Visibility);
            Assert.Equal(Visibility.Collapsed, dot.Visibility);

            var observation = TestBankStateSource.Observation();
            Task.Run(() => source.Publish(observation)).GetAwaiter().GetResult();
            ThemeTestHost.Pump();
            Assert.Equal(Visibility.Visible, number.Visibility);
            Assert.Equal("3", Assert.IsType<TextBlock>(number.Child).Text);
            Assert.Equal(Visibility.Collapsed, dot.Visibility);

            ArrangeAtWidth(960);
            Assert.True(harness.Vm.IsCompact);
            Assert.Equal(Visibility.Collapsed, number.Visibility);
            Assert.Equal(Visibility.Visible, dot.Visibility);
            Assert.Equal("Gelen Ödemeler (3)", button.ToolTip);

            // Kuyruktaki olay eski lisansa ait. Callback çalışırken kaynak artık o lisansı doğrulamıyor.
            Task.Run(() => source.Publish(observation)).GetAwaiter().GetResult();
            source.CurrentBankState = null;
            ThemeTestHost.Pump();
            Assert.Equal(Visibility.Collapsed, number.Visibility);
            Assert.Equal(Visibility.Collapsed, dot.Visibility);
            Assert.Equal("Gelen Ödemeler", button.ToolTip);

            void ArrangeAtWidth(double width)
            {
                shell.Measure(new Size(width, 900));
                shell.Arrange(new Rect(0, 0, width, 900));
                shell.UpdateLayout();
                ThemeTestHost.Pump();
            }
        });

        Assert.True(error is null, error);
    }

    /// <summary>Mantıksal ağaç: şablon uygulanmadan (yerleşim yok) içerik çocuklarını da verir.</summary>
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }
}
