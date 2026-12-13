using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Pages;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using OrderDeck.App.Views.Shell;
using OrderDeck.Core.Payments;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.Sync;

namespace OrderDeck.Tests.App;

public sealed class ManualShipmentDrawerFlowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Baglama_yaniti_gecikirken_form_kapatma_yonergeyi_kaybettirmez(bool failDecision) =>
        WhileAttaching(showTransfers: false, flow =>
        {
            var cancel = FindButton(flow.Form, "İptal");
            var close = Assert.Single(VisualChildren<Button>(flow.Host),
                button => Equals(button.ToolTip, "Kapat (ESC)"));
            Assert.False(cancel.IsEnabled);
            Assert.False(close.IsEnabled);
            Assert.False(FindButton(flow.Form, "Kaydet").IsEnabled);
            Assert.Contains(VisualChildren<TextBlock>(flow.Form), text => text.IsVisible && text.Text == "Kaydediliyor…");
            Assert.False(Assert.Single(VisualChildren<ComboBox>(flow.Form)).IsEnabled);
            var fields = VisualChildren<TextBox>(flow.Form).ToList();
            Assert.Equal(2, fields.Count);
            Assert.All(fields, field => Assert.False(field.IsEnabled));

            // Kuyruğa daha önce girmiş tıklama da kapatamaz. Esc alttaki sayfaya geçmez.
            cancel.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, cancel));
            close.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, close));
            Assert.True(flow.Stack.CloseTop());
            Assert.Same(flow.Owner, Assert.Single(flow.Stack.Items));
            Assert.False(flow.Owner.Completion.IsCompleted);

            flow.Complete(failDecision);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.True(flow.Owner.Completion.Result);
            Assert.Empty(flow.Stack.Items);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Kabuk_formu_kapatmissa_gec_gelen_kismi_sonuc_seride_ulasir(bool loseAttachReply) =>
        WhileAttaching(showTransfers: false, flow =>
        {
            // Altındaki çekmece kapanınca yığın, formu da kaldırmak zorunda.
            flow.Stack.Items[0].Close(false);
            Assert.Empty(flow.Stack.Items);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Null(flow.Shell.SalesPushWarning);
            if (loseAttachReply)
            {
                flow.LoseAttachReply();
                Assert.Equal(UnconfirmedWarning, flow.Payments.ManualEntry.ErrorMessage);
                Assert.Equal(UnconfirmedWarning, flow.Shell.SalesPushWarning);
            }
            else flow.Complete(true);
        }, withParent: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Ortulu_formda_kaybolan_baglama_yaniti_alt_cekmece_kapansa_da_seride_bir_kez_ulasir(bool page) =>
        WhileAttaching(showTransfers: false, flow =>
        {
            var parent = flow.Stack.Items[0];
            var cover = page
                ? flow.Shell.Pages!.ShowAsync("history", "Yayın Geçmişi", _ => new Grid())
                : flow.Stack.ShowAsync("Üst çekmece", _ => new Grid());
            Assert.Equal(page, flow.Owner.IsTop);
            flow.LoseAttachReply();
            Assert.False(cover.IsCompleted);
            Assert.False(flow.Opening.IsCompleted);
            Assert.Equal(UnconfirmedWarning, flow.Shell.SalesPushWarning);
            Assert.Null(flow.Payments.ManualEntry.ErrorMessage);

            if (page) Assert.True(flow.Shell.Pages!.Back());
            flow.Shell.DismissSalesPushWarningCommand.Execute(null);
            parent.Close(false);
            Assert.True(cover.IsCompletedSuccessfully);
            Assert.Empty(flow.Stack.Items);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Null(flow.Shell.SalesPushWarning);
        }, withParent: true);

    [Fact]
    public Task Baglama_sonucu_dogrulanamazsa_acik_form_kilidi_kalkar_hata_formda_kalir() =>
        WhileAttaching(showTransfers: true, flow =>
        {
            flow.LoseAttachReply();
            Assert.Equal(UnconfirmedWarning, flow.Payments.ManualEntry.ErrorMessage);
            Assert.Null(flow.Shell.SalesPushWarning);
            Assert.Same(flow.Owner, flow.Stack.Top);
            Assert.True(FindButton(flow.Form, "İptal").IsEnabled);
            Assert.True(Assert.Single(VisualChildren<ComboBox>(flow.Form)).IsEnabled);
            Assert.True(Assert.IsType<TabItem>(flow.View.FindName("TransfersTab")).IsEnabled);
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Null(flow.Shell.SalesPushWarning);
        });

    [Fact]
    public Task Baglama_beklerken_havalelere_gecis_islemi_yarida_birakmaz() =>
        WhileAttaching(showTransfers: true, flow =>
        {
            var tab = Assert.IsType<TabItem>(flow.View.FindName("TransfersTab"));
            Assert.Equal(Visibility.Visible, tab.Visibility);
            Assert.False(tab.IsEnabled);
            flow.Payments.SelectedTabIndex = 0;
            ThemeTestHost.Pump();
            Assert.Equal(1, flow.Payments.SelectedTabIndex);
            Assert.False(flow.Payments.IsHavalelerActive);
            Assert.False(tab.IsSelected);
            Assert.Same(flow.Owner, flow.Stack.Top);

            flow.Complete(false);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.True(flow.Owner.Completion.Result);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Gec_gelen_baglama_sonucu_ustteki_havale_ayrintisini_kapatmaz(bool failDecision) =>
        WhileAttaching(showTransfers: true, flow =>
        {
            var scope = flow.Payments.BankState!;
            var row = new BankTransferItem(Guid.NewGuid(), 1, "awaiting", 1m, DateTimeOffset.UnixEpoch,
                null, null, false, null, null, null, [], [], null, null, null, null, null, null, null,
                false, null, null, null);
            using var detail = new BankTransferDecisionViewModel(row, scope, () => scope, () => true,
                (_, _, _, _) => throw new InvalidOperationException(),
                (_, _, _) => throw new InvalidOperationException());
            var opened = flow.Stack.ShowAsync("Havale ayrıntısı", drawer =>
                BankTransferDecisionDrawer.Create(drawer, detail));
            var top = flow.Stack.Top;
            flow.Complete(failDecision);
            Assert.Same(top, flow.Stack.Top);
            Assert.False(opened.IsCompleted);
            Assert.True(detail.IsCurrent);

            if (failDecision) flow.Shell.DismissSalesPushWarningCommand.Execute(null);
            // Kullanıcı ayrıntıyı kapatınca tamamlanmış form yeniden kayda açılmasın.
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.True(flow.Owner.Completion.Result);
            Assert.Empty(flow.Stack.Items);
            Assert.Null(flow.Shell.SalesPushWarning);
        });

    [Fact]
    public Task Kayit_biter_bitmez_etkinlesen_havaleler_sekmesi_eski_sonucla_kapanmaz() =>
        WhileAttaching(showTransfers: true, flow =>
        {
            var manual = flow.Payments.ManualEntry;
            manual.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(manual.IsSaving) && !manual.IsSaving)
                    flow.Payments.SelectedTabIndex = 0;
            };
            flow.Complete(false);
            Assert.True(flow.Payments.IsHavalelerActive);
            Assert.True(Assert.IsType<TabItem>(flow.View.FindName("TransfersTab")).IsSelected);
            Assert.Same(flow.Owner, flow.Stack.Top);
            Assert.False(flow.Opening.IsCompleted);
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
        });

    private static string UnconfirmedWarning =>
        SalesCommandMessages.DekontShipmentFailed(SalesCommandMessages.ManualShipmentUnconfirmed);

    private sealed record PendingAttachment(DrawerStack Stack, DrawerHost Host, MainShellViewModel Shell,
        Task Opening, Drawer Owner, GelenOdemelerDrawer View, DekontEkleDrawer Form, Action<bool> Complete,
        Action LoseAttachReply)
    {
        public GelenOdemelerViewModel Payments => (GelenOdemelerViewModel)View.DataContext;
    }

    private static async Task WhileAttaching(bool showTransfers, Action<PendingAttachment> check, bool withParent = false)
    {
        using var bed = new SalesEditTestBed();
        bed.LicenseShipping(threshold: 1000m, fee: 60m);
        var username = $"test_{Guid.NewGuid():N}"[..20];
        var customer = bed.RemoteCustomer(username);
        var order = bed.RemoteOrder(bed.RemoteSession(), customer, price: 150m, username: username);
        await bed.PullAsync();
        bed.ModeOn();
        var state = new SelectedManualShipmentTests.BankState
        {
            CurrentBankState = SelectedManualShipmentTests.Observe(bed) with
            {
                Bank = showTransfers ? TestBankStateSource.Observation().Bank : null,
            },
        };
        var router = SelectedManualShipmentTests.CreateRouter(bed, state);
        var reply = bed.Server.Hold(FakeSalesServer.SalesCommands);
        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var stack = new DrawerStack();
            if (withParent) stack.ShowAsync("Alt çekmece", _ => new Grid());
            var vm = new DekontEkleViewModel(bed.Customers, bed.Sessions,
                new PaymentMatcherService(bed.LabelRepo, bed.Shipping), bed.Shipments, bed.Shipping,
                NullLogger<DekontEkleViewModel>.Instance, drawers: stack, editor: router)
            {
                CustomerPlatform = "tiktok", CustomerUsername = username, AmountText = "150",
            };
            using var harness = MainShellTestHarness.Build(drawers: stack, pages: new PageStack(), bankStateSource: state,
                gelenOdemelerFactory: _ => new GelenOdemelerViewModel(vm));
            var opening = harness.Vm.OpenDekontEkleCommand.ExecuteAsync(null);
            var owner = stack.Top!;
            var view = Assert.IsType<GelenOdemelerDrawer>(owner.Content);
            var host = new DrawerHost { DataContext = stack };
            var window = WpfWait.OffScreenWindow(host, 400, 740);
            try
            {
                var manual = Assert.IsType<TabItem>(view.FindName("ManualEntryTab"));
                manual.IsSelected = true;
                var form = Assert.IsType<DekontEkleDrawer>(manual.Content);
                Click(FindButton(form, "Kaydet"));
                var directive = Assert.IsType<ShipmentDirectiveDrawer>(stack.Top!.Content);
                Click(FindButton(directive, "Alıcı Ödemeli"));
                Assert.True(WpfWait.Until(() => stack.Top?.Content is ShipmentOrderSelectionDrawer));
                var selection = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
                window.UpdateLayout();
                Click(Assert.IsType<Button>(selection.FindName("SelectAllButton")));
                Click(Assert.Single(VisualChildren<Button>(selection), b => Equals(b.Content, "Seçilenleri bağla")));
                Assert.True(WpfWait.Until(() => reply.Arrived.IsCompleted || !vm.IsSaving));
                Assert.True(reply.Arrived.IsCompletedSuccessfully);
                ThemeTestHost.Pump();
                Assert.True(vm.IsSaving);
                Assert.Same(owner, stack.Top);
                var shipment = Assert.IsType<Guid>(bed.Server.Order(order)!.Row.ShipmentId);
                Assert.Null(bed.LabelRepo.GetById(SalesEditTestBed.N(order))!.ShipmentId);
                Assert.False(bed.Customers.GetById(SalesEditTestBed.N(customer))!.RecipientPaysActive);

                check(new PendingAttachment(stack, host, harness.Vm, opening, owner, view, form, Complete, LoseAttachReply));

                void LoseAttachReply()
                {
                    bed.Server.LoseNextResponse(FakeSalesServer.Commands);
                    reply.Release();
                    Assert.True(WpfWait.Until(() => !vm.IsSaving));
                    ThemeTestHost.Pump();
                    Assert.Single(bed.Server.CommandCalls);
                    Assert.False(bed.Customers.GetById(SalesEditTestBed.N(customer))!.RecipientPaysActive);
                }

                void Complete(bool failDecision)
                {
                    if (failDecision) bed.Server.EnqueueStatus(FakeSalesServer.Commands, 500);
                    var decisionReply = failDecision ? null : bed.Server.Hold(FakeSalesServer.SalesCommands);
                    try
                    {
                        reply.Release();
                        if (decisionReply is not null)
                        {
                            Assert.True(WpfWait.Until(() => decisionReply.Arrived.IsCompleted || !vm.IsSaving));
                            Assert.True(decisionReply.Arrived.IsCompletedSuccessfully);
                            Assert.True(vm.IsSaving);
                            if (owner.IsTop) Assert.True(stack.CloseTop());
                            Assert.False(owner.Completion.IsCompleted);
                            Assert.False(bed.Customers.GetById(SalesEditTestBed.N(customer))!.RecipientPaysActive);
                        }
                    }
                    finally { decisionReply?.Release(); }
                    Assert.True(WpfWait.Until(() => !vm.IsSaving));
                    ThemeTestHost.Pump();
                    var calls = bed.Server.CommandCalls;
                    Assert.Equal(new[] { SalesCommandKinds.AttachShipment, SalesCommandKinds.ShipmentDecision },
                        calls.Select(call => call.Command.Kind));
                    Assert.Equal("recipient-pays", calls[1].Command.Payload!.Value.GetProperty("decision").GetString());
                    Assert.Equal(SalesEditTestBed.N(shipment), bed.LabelRepo.GetById(SalesEditTestBed.N(order))!.ShipmentId);
                    Assert.Equal(failDecision ? "pending" : "recipientpays", bed.Server.Shipment(shipment)!.Row.Status);
                    Assert.Equal(!failDecision, bed.Customers.GetById(SalesEditTestBed.N(customer))!.RecipientPaysActive);
                    var expected = failDecision
                        ? "Siparişler bağlandı. " + SalesCommandMessages.ShipmentDecisionFailed(SalesCommandMessages.Failed)
                        : null;
                    Assert.Equal(expected, harness.Vm.SalesPushWarning);
                }
            }
            finally
            {
                reply.Release();
                window.Close();
            }
        });
        Assert.True(error is null, error);
    }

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
