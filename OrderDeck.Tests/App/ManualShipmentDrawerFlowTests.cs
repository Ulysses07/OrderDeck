using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Core.Payments;
using OrderDeck.Tests.Sync;

namespace OrderDeck.Tests.App;

public sealed class ManualShipmentDrawerFlowTests
{
    [Fact]
    public async Task Kaydet_once_yonerge_sonra_secici_gosterir_Esc_formu_acik_tutar_baglamadan_kapat_yazmaz()
    {
        using var bed = new SalesEditTestBed();
        bed.LicenseShipping(threshold: 1000m, fee: 60m);
        var username = $"test_{Guid.NewGuid():N}"[..20];
        var session = bed.RemoteSession();
        var customer = bed.RemoteCustomer(username);
        var order = bed.RemoteOrder(session, customer, price: 150m, username: username);
        await bed.PullAsync();
        bed.ModeOn();
        var state = new SelectedManualShipmentTests.BankState
        {
            CurrentBankState = SelectedManualShipmentTests.Observe(bed),
        };
        var router = SelectedManualShipmentTests.CreateRouter(bed, state);
        var customerId = SalesEditTestBed.N(customer);
        var before = bed.Snapshot();
        Assert.Null(RecipientPaysStamp());

        var error = ThemeTestHost.RunOnSta(() => Dispatcher.CurrentDispatcher.Invoke(() =>
        {
            var drawers = new RecordingDrawers();
            var vm = new DekontEkleViewModel(
                bed.Customers, bed.Sessions, new PaymentMatcherService(bed.LabelRepo, bed.Shipping),
                bed.Shipments, bed.Shipping, NullLogger<DekontEkleViewModel>.Instance,
                drawers: drawers, editor: router)
            {
                AmountText = "150",
                CustomerPlatform = "tiktok",
                CustomerUsername = username,
            };
            var formClosed = drawers.ShowAsync("Elle gir", drawer => new DekontEkleDrawer(drawer, vm));
            var formDrawer = Assert.Single(drawers.Stack.Items);
            var formView = Assert.IsType<DekontEkleDrawer>(formDrawer.Content);
            var save = FindButton(formView, "Kaydet");

            ShipmentOrderSelectionDrawer OpenSelection()
            {
                Click(save);
                Assert.True(WpfWait.Until(() => drawers.Stack.Items.Count > 1 || !vm.IsSaving));
                var directiveDrawer = drawers.Stack.Top!;
                Assert.Equal("Kargo Ücreti Eksik", directiveDrawer.Title);
                var directive = Assert.IsType<ShipmentDirectiveDrawer>(directiveDrawer.Content);
                Assert.Equal(2, drawers.Stack.Items.Count);

                // Bayrağı erken yazan akış bu gerçek yönerge düğmesinden sonra yakalanır.
                Click(FindButton(directive, "Alıcı Ödemeli"));
                Assert.True(WpfWait.Until(() => drawers.Stack.Top?.Content is ShipmentOrderSelectionDrawer || !vm.IsSaving));
                Assert.Equal(2, drawers.Stack.Items.Count);
                var selection = Assert.IsType<ShipmentOrderSelectionDrawer>(drawers.Stack.Top!.Content);
                var selectionVm = Assert.IsType<ShipmentOrderSelectionViewModel>(selection.DataContext);
                Assert.Equal(order, Assert.Single(selectionVm.Groups.SelectMany(group => group.Products)).Order.Id);
                AssertUnchanged();
                return selection;
            }

            OpenSelection();
            var dismissedSelection = drawers.Stack.Top!.Completion;
            // Kabuğun Esc işleyicisi de üst çekmece için bu yolu çağırır.
            Assert.True(drawers.CloseTop());
            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.True(dismissedSelection.IsCompletedSuccessfully);
            Assert.False(dismissedSelection.Result);
            Assert.Same(formDrawer, Assert.Single(drawers.Stack.Items));
            Assert.False(formClosed.IsCompleted);
            AssertUnchanged();

            var reopened = OpenSelection();
            var close = Assert.IsType<Button>(reopened.FindName("CloseWithoutAttachButton"));
            ThemeTestHost.Pump();
            Assert.Equal("Bağlamadan kapat", close.Content);
            Click(close);

            Assert.True(WpfWait.Until(() => formClosed.IsCompleted));
            Assert.True(formClosed.IsCompletedSuccessfully);
            Assert.True(formClosed.Result);
            Assert.Empty(drawers.Stack.Items);
            Assert.Equal(new[]
            {
                typeof(DekontEkleDrawer),
                typeof(ShipmentDirectiveDrawer), typeof(ShipmentOrderSelectionDrawer),
                typeof(ShipmentDirectiveDrawer), typeof(ShipmentOrderSelectionDrawer),
            }, drawers.Opened);
            AssertUnchanged();
        }));

        Assert.Null(error);

        long? RecipientPaysStamp() => bed.Scalar<long?>(
            "SELECT RecipientPaysChangedAt FROM Customer WHERE Id = @customerId", new { customerId });

        void AssertUnchanged()
        {
            Assert.Empty(bed.Server.CommandCalls);
            Assert.Null(RecipientPaysStamp());
            Assert.False(bed.Customers.GetById(customerId)!.RecipientPaysActive);
            Assert.Null(bed.LabelRepo.GetById(SalesEditTestBed.N(order))!.ShipmentId);
            Assert.Equal(0, bed.Scalar<int>("SELECT COUNT(*) FROM Payment"));
            Assert.Equal(before, bed.Snapshot());
        }
    }

    [Theory]
    [InlineData("210", false, true, null)]
    [InlineData("200", false, false, 10)]
    [InlineData("210", true, false, null)]
    public async Task Kaydet_on_isareti_tutar_ve_bagli_hesabin_bagsiz_siparisine_gore_gosterir(
        string amount, bool withSiblingOrder, bool expectedMarked, int? expectedShortBy)
    {
        using var bed = new SalesEditTestBed();
        bed.LicenseShipping(threshold: 1000m, fee: 60m);
        var username = $"test_{Guid.NewGuid():N}"[..20];
        var session = bed.RemoteSession();
        var customer = bed.RemoteCustomer(username);
        var order = bed.RemoteOrder(session, customer, price: 150m, username: username);
        Guid? sibling = null;
        if (withSiblingOrder)
        {
            sibling = Guid.NewGuid();
            var siblingUsername = $"test_{Guid.NewGuid():N}"[..20];
            bed.Server.SeedCustomer(sibling.Value, "instagram", siblingUsername, displayName: null);
            // Aynı yayın: ön işareti kaldıran tek fark bağlı hesaptaki sipariş.
            var siblingOrder = bed.RemoteOrder(session, sibling.Value, price: 80m, username: siblingUsername);
            bed.Server.MutateOrder(siblingOrder, row => row with { Platform = "instagram" });
        }
        await bed.PullAsync();
        bed.ModeOn();
        if (sibling is { } siblingId)
        {
            var linkedId = SalesEditTestBed.N(siblingId);
            var groupId = Guid.NewGuid().ToString("N");
            bed.Customers.SetGroupId(SalesEditTestBed.N(customer), groupId);
            bed.Customers.SetGroupId(linkedId, groupId);
            Assert.Equal("instagram", Assert.Single(bed.LabelRepo.GetUnattachedByCustomer(linkedId)).Platform);
            Assert.Contains(linkedId, bed.Customers.GetPaymentPerson(SalesEditTestBed.N(customer)).MemberIds);
        }
        bed.Server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200, JsonSerializer.Serialize(new
        {
            canSuggestSelection = true,
            orders = new[] { new { orderId = order, version = bed.Server.Order(order)!.Version,
                sessionId = session, paidRequest = false } },
        }));
        var state = new SelectedManualShipmentTests.BankState
        {
            CurrentBankState = SelectedManualShipmentTests.Observe(bed) with
                { SupportsManualShipmentCandidateProof = true },
        };
        var router = SelectedManualShipmentTests.CreateRouter(bed, state);
        var before = bed.Snapshot();

        var error = ThemeTestHost.RunOnSta(() => Dispatcher.CurrentDispatcher.Invoke(() =>
        {
            var drawers = new RecordingDrawers();
            var vm = new DekontEkleViewModel(
                bed.Customers, bed.Sessions, new PaymentMatcherService(bed.LabelRepo, bed.Shipping),
                bed.Shipments, bed.Shipping, NullLogger<DekontEkleViewModel>.Instance,
                drawers: drawers, editor: router, labelRepository: bed.LabelRepo)
            {
                AmountText = amount,
                CustomerPlatform = "tiktok",
                CustomerUsername = username,
            };
            var formClosed = drawers.ShowAsync("Elle gir", drawer => new DekontEkleDrawer(drawer, vm));
            var formDrawer = Assert.Single(drawers.Stack.Items);
            var form = Assert.IsType<DekontEkleDrawer>(formDrawer.Content);

            Click(FindButton(form, "Kaydet"));
            Assert.True(WpfWait.Until(() => drawers.Stack.Items.Count > 1 || !vm.IsSaving));
            var selector = Assert.IsType<ShipmentOrderSelectionDrawer>(drawers.Stack.Top!.Content);
            var selectionVm = Assert.IsType<ShipmentOrderSelectionViewModel>(selector.DataContext);
            var stream = Assert.Single(selectionVm.Groups);
            var product = Assert.Single(stream.Products);
            Assert.Equal(order, product.Order.Id);
            Assert.Equal(expectedMarked, product.IsSelected);
            Assert.Equal(expectedMarked, selectionVm.CanSubmit);
            Assert.Equal((decimal?)expectedShortBy, selectionVm.ShortBy);

            selector.Measure(new Size(400, 500));
            selector.Arrange(new Rect(0, 0, 400, 500));
            ThemeTestHost.Pump();
            selector.UpdateLayout();
            var check = Assert.Single(VisualChildren<CheckBox>(selector));
            Assert.Same(product, check.DataContext);
            Assert.Equal<bool?>(expectedMarked, check.IsChecked);

            var cancel = Assert.IsType<Button>(selector.FindName("CancelButton"));
            Assert.Equal("Vazgeç", cancel.Content);
            Click(cancel);
            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.Null(vm.ErrorMessage);
            Assert.Null(selectionVm.Result);
            Assert.Same(formDrawer, Assert.Single(drawers.Stack.Items));
            Assert.False(formClosed.IsCompleted);
        }));

        Assert.Null(error);
        Assert.Empty(bed.Server.CommandCalls);
        Assert.Equal(before, bed.Snapshot());
        Assert.Equal(0, bed.Scalar<int>("SELECT COUNT(*) FROM Payment"));
    }

    private sealed class RecordingDrawers : IDrawerService
    {
        public DrawerStack Stack { get; } = new();
        public List<Type> Opened { get; } = [];

        public Task<bool> ShowAsync(string title, Func<Drawer, object> buildContent) =>
            Stack.ShowAsync(title, drawer =>
            {
                var content = buildContent(drawer);
                Opened.Add(content.GetType());
                return content;
            });

        public bool CloseTop() => Stack.CloseTop();
    }

    private static void Click(Button button)
    {
        ThemeTestHost.Pump();
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    private static Button FindButton(DependencyObject root, string caption) =>
        Assert.Single(Buttons(root), button => Equals(button.Content, caption));

    private static IEnumerable<Button> Buttons(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is Button button)
                yield return button;
            foreach (var descendant in Buttons(child))
                yield return descendant;
        }
    }

    private static IEnumerable<T> VisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T element)
                yield return element;
            foreach (var descendant in VisualChildren<T>(child))
                yield return descendant;
        }
    }
}
