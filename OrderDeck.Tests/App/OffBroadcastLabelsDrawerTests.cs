using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FluentAssertions;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using Label = OrderDeck.Core.Sales.Label;

namespace OrderDeck.Tests.App;

/// <summary>
/// "Basılmamış yayın dışı etiketler" çekmecesinin gerçek görünümü (plan 2026-12-18 W04 incelemesi). Kabuk testleri
/// çekmeceyi kurmaz; burada XAML'ın kaynak anahtarları ve bağları çalışma anında kurulur. Gün → müşteri gruplaması ve
/// başlıkları görünümde, kuyruktaki satır seçilemez, seçim yeniden yüklemede kimlikle korunur, kabuğun kapatma isteği
/// (yayın başladı) çekmeceyi kapatır.
/// </summary>
public sealed class OffBroadcastLabelsDrawerTests
{
    private static Label Row(string id, string sessionId, string customerId, string username, string? displayName,
        long addedAt, string code, decimal price) =>
        new(id, sessionId, customerId, "tiktok", username, "Mavi XL aldım", code, price, addedAt, PrintedAt: null,
            DisplayName: displayName);

    [Fact]
    public void Liste_GunVeMusteriyeGoreKurulur_SecimKorunur_KapatmaIstegiCekmeceyiKapatir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            // Depo gün ve eklenme sırasıyla verir (LabelRepository.GetUnprintedOffBroadcast).
            var labels = new List<Label>
            {
                Row("a1", "gun-17", "c-a", "alici_a", "Alıcı A", 100, "SK00101", 120m),
                Row("b1", "gun-17", "c-b", "alici_b", null, 110, "SK00202", 130m),
                Row("a2", "gun-17", "c-a", "alici_a", "Alıcı A", 120, "SK00303", 140m),
                Row("a3", "gun-18", "c-a", "alici_a", "Alıcı A", 130, "SK00404", 150m),
            };
            var days = new Dictionary<string, string> { ["gun-17"] = "2026-12-17", ["gun-18"] = "2026-12-18" };
            var queued = new HashSet<string> { "a2" };
            var vm = new OffBroadcastLabelsViewModel(() => labels, sid => days.GetValueOrDefault(sid),
                queued.Contains, ids => ids.Count);
            vm.Load();

            vm.Days.Select(d => d.Title).Should().Equal("17.12.2026 Perşembe", "18.12.2026 Cuma");
            vm.Days[0].Customers.Select(c => c.Name).Should().Equal(new[] { "Alıcı A", "alici_b" },
                "müşteri ilk görüldüğü sırayla; görünen ad yoksa kullanıcı adı");
            vm.Days[0].Customers[0].Rows.Select(r => r.Id).Should().Equal("a1", "a2");
            vm.Days[1].Customers.Should().ContainSingle().Which.Rows.Select(r => r.Id).Should().Equal("a3");

            var stack = new DrawerStack();
            var closed = stack.ShowAsync("Basılmamış yayın dışı etiketler", d => OffBroadcastLabelsDrawer.Create(d, vm));
            var view = Assert.IsType<OffBroadcastLabelsDrawer>(stack.Top!.Content);
            var window = WpfWait.OffScreenWindow(view, 420, 700);
            try
            {
                ThemeTestHost.Pump();
                window.UpdateLayout();

                var texts = Descendants<TextBlock>(view).Select(t => t.Text).ToList();
                texts.Should().Contain(new[] { "17.12.2026 Perşembe", "18.12.2026 Cuma", "alici_b" });
                texts.Count(t => t == "Alıcı A").Should().Be(2, "müşteri her gününde ayrı başlık alır");
                var checks = Descendants<CheckBox>(view).ToList();
                checks.Select(c => ((OffBroadcastLabelRowViewModel)c.DataContext).Id).Should()
                    .Equal("a1", "a2", "b1", "a3");
                checks.Single(c => ((OffBroadcastLabelRowViewModel)c.DataContext).Id == "a2").IsEnabled.Should()
                    .BeFalse("kuyruktaki satır seçilemez");
                Descendants<TextBlock>(view).Where(t => t.Text == "Kuyrukta" && t.IsVisible).Should().ContainSingle();

                checks.Single(c => ((OffBroadcastLabelRowViewModel)c.DataContext).Id == "a3").IsChecked = true;
                vm.SelectedIds.Should().Equal("a3");
                vm.AddToQueueLabel.Should().Be("Kuyruğa ekle (1)");

                // Akış indi: liste yeniden kurulur, seçim kimlikle korunur ve yeni görünümde işaretli.
                labels.RemoveAt(1);
                vm.Load();
                ThemeTestHost.Pump();
                window.UpdateLayout();
                vm.SelectedIds.Should().Equal("a3");
                vm.Days[0].Customers.Select(c => c.Name).Should().Equal("Alıcı A");
                Descendants<CheckBox>(view)
                    .Single(c => ((OffBroadcastLabelRowViewModel)c.DataContext).Id == "a3").IsChecked.Should().BeTrue();

                vm.RequestClose();
                closed.IsCompleted.Should().BeTrue("kabuğun kapatma isteği çekmeceyi kapatır");
                closed.Result.Should().BeFalse();
                stack.IsOpen.Should().BeFalse();
            }
            finally
            {
                window.Close();
            }
        });

        Assert.True(error is null, error);
    }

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
