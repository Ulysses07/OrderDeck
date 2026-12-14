using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sales;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Core.Payments;
using OrderDeck.Tests.Sync;

namespace OrderDeck.Tests.App;

public sealed class DekontEkleDrawerAccessibilityTests
{
    [Fact]
    public async Task Aday_dogrulamasi_basarisiz_olunca_acik_form_hatayi_canli_bolgede_sunar()
    {
        using var bed = new SalesEditTestBed();
        var (_, customer, _) = await bed.RemoteLabelAsync();
        var customerId = SalesEditTestBed.N(customer);
        var username = bed.Customers.GetById(customerId)!.Username;
        bed.LicenseShipping(threshold: 1000m, fee: 0m);
        bed.ModeOn();

        var error = ThemeTestHost.RunOnSta(() =>
        {
            const string warning = "Sipariş adayları sunucudan doğrulanamadı.";
            var selection = new ManualShipmentSelection(true, null, []);
            var verification = new TaskCompletionSource<ManualShipmentSelection>(TaskCreationOptions.RunContinuationsAsynchronously);
            var editor = new Mock<ILabelEditor>(MockBehavior.Strict);
            editor.Setup(e => e.GetManualShipmentMode()).Returns((true, (long?)null));
            editor.Setup(e => e.GetManualShipmentCandidates(customerId)).Returns(selection);
            editor.Setup(e => e.IsManualShipmentSelectionCurrent(customerId, selection)).Returns(true);
            editor.Setup(e => e.VerifyManualShipmentCandidatesAsync(selection, CancellationToken.None)).Returns(verification.Task);

            var stack = new DrawerStack();
            var vm = new DekontEkleViewModel(bed.Customers, bed.Sessions,
                new PaymentMatcherService(bed.LabelRepo, bed.Shipping), bed.Shipments, bed.Shipping,
                NullLogger<DekontEkleViewModel>.Instance, drawers: stack, editor: editor.Object)
            {
                AmountText = "150",
                CustomerPlatform = "tiktok",
                CustomerUsername = username,
            };
            var closed = stack.ShowAsync("Elle gir", drawer => new DekontEkleDrawer(drawer, vm));
            var view = Assert.IsType<DekontEkleDrawer>(stack.Top!.Content);
            var window = WpfWait.OffScreenWindow(view, 400, 600);
            try
            {
                ThemeTestHost.Pump();
                var save = Assert.Single(Descendants<Button>(view), button => Equals(button.Content, "Kaydet"));
                var errorText = Assert.Single(Descendants<TextBlock>(view), text =>
                    text.GetBindingExpression(TextBlock.TextProperty)?.ParentBinding.Path.Path == nameof(DekontEkleViewModel.ErrorMessage));

                ((IInvokeProvider)new ButtonAutomationPeer(save).GetPattern(PatternInterface.Invoke)!).Invoke();
                Assert.True(WpfWait.Until(() => vm.IsSaving));
                Assert.False(errorText.IsVisible);

                verification.SetResult(new ManualShipmentSelection(true, warning, []));
                Assert.True(WpfWait.Until(() => !vm.IsSaving && errorText.IsVisible));
                ThemeTestHost.Pump();

                var peer = Assert.IsAssignableFrom<AutomationPeer>(UIElementAutomationPeer.FromElement(errorText));
                Assert.Equal(AutomationLiveSetting.Polite, peer.GetLiveSetting());
                Assert.Equal(warning, peer.GetName());
                Assert.False(closed.IsCompleted);
                Assert.Same(view, Assert.Single(stack.Items).Content);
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
