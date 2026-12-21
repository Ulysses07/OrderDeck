using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
    private static MergeConfirmViewModel Vm()
    {
        Customer Account() => new(Guid.NewGuid().ToString("N"), "instagram", "u" + Guid.NewGuid().ToString("N")[..10],
            null, null, 1, 1, false, null, null, 0, 0m, null, null, TestPhone.NewE164());
        return new MergeConfirmViewModel(new List<(Customer, bool)> { (Account(), false), (Account(), false) });
    }

    private static void Click(MergeConfirmDrawer view, string name)
        => Assert.IsType<Button>(view.FindName(name)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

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
