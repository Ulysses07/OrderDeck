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
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Licensing.Storage;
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
            var closeButtons = VisualChildren<Button>(flow.Host)
                .Where(button => Equals(button.ToolTip, "Kapat (ESC)")).ToArray();
            Assert.Equal(2, closeButtons.Length);
            Assert.False(cancel.IsEnabled);
            Assert.All(closeButtons, button => Assert.False(button.IsEnabled));
            Assert.False(FindButton(flow.Form, "Kaydet").IsEnabled);
            Assert.Contains(VisualChildren<TextBlock>(flow.Form), text => text.IsVisible && text.Text == "Kaydediliyor…");
            Assert.False(Assert.Single(VisualChildren<ComboBox>(flow.Form)).IsEnabled);
            var fields = VisualChildren<TextBox>(flow.Form).ToList();
            Assert.Equal(2, fields.Count);
            Assert.All(fields, field => Assert.False(field.IsEnabled));

            // Kuyruğa daha önce girmiş tıklama da kapatamaz. Esc alttaki sayfaya geçmez.
            cancel.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, cancel));
            foreach (var close in closeButtons)
                close.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, close));
            Assert.True(flow.Stack.CloseTop());
            Assert.Equal(new[] { flow.Owner, flow.Selector }, flow.Stack.Items);
            Assert.False(flow.Selector.Completion.IsCompleted);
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
            Assert.Equal(page, flow.Selector.IsTop);
            Assert.False(flow.Owner.IsTop);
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
            Assert.Same(flow.Selector, flow.Stack.Top);
            Assert.False(flow.Owner.CanClose);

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

    [Theory]
    [InlineData("aynı")]
    [InlineData("tutar")]
    [InlineData("müşteri")]
    public Task Sekme_gecisinden_sonraki_bayatlik_yalniz_ayni_odemenin_on_isaretini_engeller(string change)
    {
        var otherUsername = $"test_{Guid.NewGuid():N}"[..20];
        Guid otherOrder = default;
        return WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            Assert.NotNull(Assert.IsType<ShipmentOrderSelectionViewModel>(flow.Selection.DataContext).PreMarkNotice);
            server.MutateOrder(flow.Order, row => row with { Price = 145m });
            var reply = server.Hold(FakeSalesServer.SalesCommands);
            try
            {
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => reply.Arrived.IsCompleted));
                flow.ForceCloseSelector();
                flow.Payments.SelectedTabIndex = 0;
                Assert.True(flow.Payments.IsHavalelerActive);
                if (change != "aynı")
                {
                    flow.Payments.SelectedTabIndex = 1;
                    if (change == "tutar") vm.AmountText = "211";
                    else vm.CustomerUsername = otherUsername;
                }
            }
            finally { reply.Release(); }

            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.Equal("Siparişler değiştiği için bağlanmadı. Güncel listeyi açıp yeniden seçin.", flow.Shell.SalesPushWarning);
            flow.Shell.DismissSalesPushWarningCommand.Execute(null);
            flow.Payments.SelectedTabIndex = 1;
            var order = change == "müşteri" ? otherOrder : flow.Order;
            server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200, JsonSerializer.Serialize(new
            {
                canSuggestSelection = true,
                orders = new[] { new { orderId = order, version = server.Order(order)!.Version,
                    sessionId = flow.Session, paidRequest = false } },
            }));
            Click(FindButton(flow.Form, "Kaydet"));
            Assert.True(WpfWait.Until(() => flow.Stack.Top?.Content is ShipmentOrderSelectionDrawer || !vm.IsSaving));
            var view = Assert.IsType<ShipmentOrderSelectionDrawer>(flow.Stack.Top!.Content);
            var current = Assert.IsType<ShipmentOrderSelectionViewModel>(view.DataContext);
            var row = Assert.Single(Assert.Single(current.Groups).Products);
            Assert.Equal(order, row.Order.Id);
            Assert.Equal(change == "müşteri" ? 150m : 145m, row.Order.Price);
            Assert.Equal(change == "aynı", current.IsStale);
            Assert.Equal(change != "aynı", row.IsSelected);
            Assert.Equal(change != "aynı", current.PreMarkNotice is not null);
            Assert.Equal(change != "aynı", current.CanSubmit);
            Assert.Single(server.CommandCalls);
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Null(flow.Shell.SalesPushWarning);
        }, proof: true, seed: (bed, session) =>
        {
            if (change == "müşteri")
                otherOrder = bed.RemoteOrder(session, bed.RemoteCustomer(otherUsername), username: otherUsername);
        });
    }

    [Theory]
    [InlineData(false, "sekme", false)]
    [InlineData(true, "sekme", false)]
    [InlineData(false, "düzenleme", false)]
    [InlineData(true, "düzenleme", false)]
    [InlineData(true, "düzenleme", true)]
    [InlineData(false, "kapanış", false)]
    [InlineData(true, "kapanış", false)]
    public Task Gec_gelen_normal_baglama_sonucu_geri_donulen_formu_kapatmaz_ve_satir_ici_hata_birakmaz(
        bool loseReply, string action, bool modeReadFails) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            var reply = server.Hold(FakeSalesServer.SalesCommands);
            try
            {
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => reply.Arrived.IsCompleted));
                if (action == "kapanış")
                {
                    flow.Stack.Items[0].Close(false);
                    Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
                    Assert.Empty(flow.Stack.Items);
                }
                else
                {
                    flow.ForceCloseSelector();
                    if (action == "düzenleme") vm.AmountText = "211";
                    else
                    {
                        flow.Payments.SelectedTabIndex = 0;
                        Assert.True(flow.Payments.IsHavalelerActive);
                        flow.Payments.SelectedTabIndex = 1;
                    }
                    flow.State.Publish(flow.State.CurrentBankState);
                }
                Assert.Null(flow.Shell.SalesPushWarning);
                if (loseReply) server.LoseNextResponse(FakeSalesServer.Commands);
                if (modeReadFails)
                {
                    // Yanıtın kapsam denetiminden sonraki form yenilemesinde kip okunamasın.
                    flow.State.BeforeRead = () =>
                    {
                        flow.State.BeforeRead = null;
                        flow.ModeReads.FailNext = true;
                    };
                }
            }
            finally { reply.Release(); }

            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            ThemeTestHost.Pump();
            Assert.Null(flow.State.BeforeRead);
            Assert.False(flow.ModeReads.FailNext);
            if (action != "kapanış")
            {
                Assert.Same(flow.Owner, flow.Stack.Top);
                Assert.False(flow.Opening.IsCompleted);
                Assert.Equal(action == "düzenleme" ? "211" : "210", vm.AmountText);
                // Sonuç şeride teslim edildikten sonraki satış turunda kip okunamıyor.
                Assert.Null(vm.ErrorMessage);
                flow.ModeReads.FailNext = true;
                flow.State.Publish(flow.State.CurrentBankState);
                Assert.False(flow.ModeReads.FailNext);
            }
            Assert.Null(vm.ErrorMessage);
            Assert.Equal(loseReply ? UnconfirmedWarning : "Siparişler bağlandı. Kargo durumunu dosyadan kontrol edin.",
                flow.Shell.SalesPushWarning);
            Assert.Single(server.CommandCalls);
            Assert.NotNull(server.Order(flow.Order)!.Row.ShipmentId);
            flow.Shell.DismissSalesPushWarningCommand.Execute(null);
            if (action != "kapanış") Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Null(flow.Shell.SalesPushWarning);
        }, withParent: action == "kapanış");

    [Theory]
    [InlineData("Esc", false)]
    [InlineData("Kapat", false)]
    [InlineData("Vazgeç", false)]
    [InlineData("Esc", true)]
    [InlineData("Kapat", true)]
    [InlineData("Vazgeç", true)]
    public Task Yonergesiz_baglamada_secici_kilitlenir_zorunlu_kapanista_ikinci_gonderim_yapilmaz(
        string exit, bool heartbeat) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            var reply = server.Hold(FakeSalesServer.SalesCommands);
            try
            {
                var attach = flow.Attach;
                Click(attach);
                Assert.True(WpfWait.Until(() => reply.Arrived.IsCompleted));
                ThemeTestHost.Pump();
                Assert.True(vm.IsSaving);
                Assert.False(flow.Selector.CanClose);
                Assert.True(flow.Owner.CanClose);
                Assert.False(attach.IsEnabled);
                Assert.False(Assert.IsType<Button>(flow.Selection.FindName("CloseWithoutAttachButton")).IsEnabled);
                var cancel = Assert.IsType<Button>(flow.Selection.FindName("CancelButton"));
                var close = Assert.Single(VisualChildren<Button>(flow.Host),
                    b => Equals(b.ToolTip, "Kapat (ESC)") && b.DataContext == flow.Selector);
                Assert.False(cancel.IsEnabled);
                Assert.False(close.IsEnabled);
                attach.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, attach));
                if (exit == "Esc") Assert.True(flow.Stack.CloseTop());
                else
                {
                    var button = exit == "Kapat" ? close : cancel;
                    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
                }
                Assert.Same(flow.Selector, flow.Stack.Top);
                Assert.False(flow.Selector.Completion.IsCompleted);
                Assert.False(flow.Owner.Completion.IsCompleted);

                // Kullanıcı kapatamaz. Kabuk seçiciyi zorunlu kapatırsa eski komut yine tek kalır.
                flow.ForceCloseSelector();
                ThemeTestHost.Pump();
                Assert.Same(flow.Owner, flow.Stack.Top);
                Assert.True(FindButton(flow.Form, "İptal").IsEnabled);
                Assert.False(FindButton(flow.Form, "Kaydet").IsEnabled);
                var tab = Assert.IsType<TabItem>(flow.View.FindName("TransfersTab"));
                Assert.True(tab.IsEnabled);
                if (exit == "Esc") Click(FindButton(flow.Form, "İptal"));
                else
                {
                    tab.IsSelected = true;
                    Assert.True(flow.Payments.IsHavalelerActive);
                }
                Assert.Equal(exit == "Esc", flow.Owner.Completion.IsCompleted);
                Assert.True(vm.IsSaving);
            }
            finally { reply.Release(); }

            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            ThemeTestHost.Pump();
            Assert.Equal(SalesCommandKinds.AttachShipment, Assert.Single(server.CommandCalls).Command.Kind);
            Assert.NotNull(server.Order(flow.Order)!.Row.ShipmentId);
            if (exit != "Esc")
            {
                Assert.Same(flow.Owner, flow.Stack.Top);
                Assert.True(flow.Payments.IsHavalelerActive);
                Assert.True(flow.Stack.CloseTop());
            }
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
        }, heartbeat: heartbeat);

    [Fact]
    public Task Sayfa_arkasinda_tamamlanan_baglama_yeni_form_acilinca_kaybolmaz() =>
        WithSelection(flow =>
        {
            var pages = flow.Shell.Pages!;
            var banners = new ShellBanners { DataContext = flow.Shell };
            var page = new PageHost { DataContext = pages };
            var layers = new Grid { Children = { banners, page } };
            var window = WpfWait.OffScreenWindow(layers, 900, 720);
            try
            {
                var reply = flow.Bed.Server.Hold(FakeSalesServer.SalesCommands);
                try
                {
                    Click(flow.Attach);
                    Assert.True(WpfWait.Until(() => reply.Arrived.IsCompleted));
                    _ = pages.ShowAsync("history", "Yayın Geçmişi", _ => new Grid());
                    ThemeTestHost.Pump();
                }
                finally { reply.Release(); }

                Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
                window.UpdateLayout();
                var message = Assert.Single(VisualChildren<TextBlock>(banners),
                    t => t.IsVisible && t.Text == "Siparişler bağlandı.");
                DependencyObject HitMessage() => (DependencyObject)layers.InputHitTest(message.TranslatePoint(
                    new Point(message.ActualWidth / 2, message.ActualHeight / 2), layers));
                Assert.True(page.IsAncestorOf(HitMessage()));

                var reopened = flow.Shell.OpenDekontEkleCommand.ExecuteAsync(null);
                Assert.IsType<GelenOdemelerDrawer>(flow.Stack.Top!.Content);
                Assert.Equal("history", pages.CurrentKey);
                Assert.True(pages.Back());
                ThemeTestHost.Pump();
                window.UpdateLayout();
                Assert.True(message.IsVisible);
                Assert.True(banners.IsAncestorOf(HitMessage()));
                Assert.True(flow.Stack.CloseTop());
                Assert.True(WpfWait.Until(() => reopened.IsCompletedSuccessfully));
            }
            finally { window.Close(); }
        }, heartbeat: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Yonergesiz_baglamada_basari_kabukta_belirsiz_sonuc_formda_gorunur(bool loseReply) =>
        WithSelection(flow =>
        {
            var server = flow.Bed.Server;
            var banners = new ShellBanners { DataContext = flow.Shell };
            var window = WpfWait.OffScreenWindow(banners, 900, 200);
            try
            {
                if (loseReply) server.LoseNextResponse(FakeSalesServer.Commands);
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => !flow.Payments.ManualEntry.IsSaving));
                ThemeTestHost.Pump();
                Assert.Equal(SalesCommandKinds.AttachShipment, Assert.Single(server.CommandCalls).Command.Kind);
                Assert.NotNull(server.Order(flow.Order)!.Row.ShipmentId);
                Assert.Null(flow.Shell.SalesPushWarning);
                var success = VisualChildren<TextBlock>(banners)
                    .Where(t => t.IsVisible && t.Text == "Siparişler bağlandı.").ToArray();
                if (loseReply)
                {
                    Assert.Empty(success);
                    Assert.Same(flow.Owner, Assert.Single(flow.Stack.Items));
                    var error = Assert.IsType<TextBlock>(flow.Form.FindName("SaveError"));
                    Assert.True(error.IsVisible);
                    Assert.Equal(UnconfirmedWarning, error.Text);
                    Assert.True(flow.Stack.CloseTop());
                }
                else
                {
                    Assert.True(flow.Owner.Completion.IsCompletedSuccessfully);
                    Assert.True(flow.Owner.Completion.Result);
                    Assert.Empty(flow.Stack.Items);
                    var message = Assert.Single(success);
                    var dismiss = Assert.Single(VisualChildren<Button>(banners),
                        b => b.IsVisible && Equals(b.Content, "Tamam"));
                    dismiss.Command.Execute(null);
                    Assert.False(message.IsVisible);
                }
                Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            }
            finally { window.Close(); }
        }, heartbeat: true);

    [Theory]
    [InlineData("Esc")]
    [InlineData("İptal")]
    [InlineData("Kapsam kaybı")]
    public Task Ilk_aday_dogrulamasinda_form_iptali_sessiz_kapsam_kaybi_satir_icidir(string action) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            // Henüz komut göndermeden forma dön. Yeni kaydın ilk aday sorgusunu beklet.
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.Same(flow.Owner, Assert.Single(flow.Stack.Items));
            server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200, JsonSerializer.Serialize(new
            {
                canSuggestSelection = true,
                orders = new[] { new { orderId = flow.Order, version = server.Order(flow.Order)!.Version,
                    sessionId = flow.Session, paidRequest = false } },
            }));
            var proof = server.Hold(FakeSalesServer.ManualShipmentCandidates);
            var cancelled = action != "Kapsam kaybı";
            try
            {
                Click(FindButton(flow.Form, "Kaydet"));
                Assert.True(WpfWait.Until(() => proof.Arrived.IsCompleted));
                Assert.True(vm.IsSaving);
                Assert.Same(flow.Owner, Assert.Single(flow.Stack.Items));
                if (action == "Esc") Assert.True(flow.Stack.CloseTop());
                else if (action == "İptal") Click(FindButton(flow.Form, "İptal"));
                else flow.State.Publish(null);
                Assert.Equal(cancelled, flow.Owner.Completion.IsCompleted);
            }
            finally { proof.Release(); }

            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.Empty(server.CommandCalls);
            Assert.Empty(server.Faults);
            Assert.Null(vm.ShipmentWarning);
            Assert.Null(flow.Shell.SalesPushWarning);
            Assert.Equal(cancelled ? null : "Satış senkronu, oturum veya müşteri değişti. Yeniden kaydedip siparişleri seçin.",
                vm.ErrorMessage);
            if (!cancelled)
            {
                Assert.Same(flow.Owner, Assert.Single(flow.Stack.Items));
                Assert.True(flow.Stack.CloseTop());
            }
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Empty(flow.Stack.Items);
            Assert.Null(flow.Shell.SalesPushWarning);
        }, proof: true);

    [Fact]
    public Task Gonderim_oncesi_secici_kapsamini_kaybedince_hata_gorunur_formda_kalir() =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            flow.State.Publish(null);
            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.Same(flow.Owner, Assert.Single(flow.Stack.Items));
            Assert.Equal("Satış senkronu, oturum veya müşteri değişti. Yeniden kaydedip siparişleri seçin.",
                vm.ErrorMessage);
            Assert.Null(vm.ShipmentWarning);
            Assert.Null(flow.Shell.SalesPushWarning);
            Assert.Empty(flow.Bed.Server.CommandCalls);
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Null(flow.Shell.SalesPushWarning);
        });

    [Theory]
    [InlineData("Kargo Beklesin")]
    [InlineData("Alıcı Ödemeli")]
    public Task Bayat_yonergeli_baglamada_aday_dogrulanirken_kapsam_kaybi_seride_bir_kez_ulasir(string directive) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            server.MutateOrder(flow.Order, row => row with { Price = 145m });
            server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200, JsonSerializer.Serialize(new
            {
                canSuggestSelection = true,
                orders = new[] { new { orderId = flow.Order, version = server.Order(flow.Order)!.Version,
                    sessionId = flow.Session, paidRequest = false } },
            }));
            var proof = server.Hold(FakeSalesServer.ManualShipmentCandidates);
            try
            {
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => proof.Arrived.IsCompleted));
                Assert.Same(flow.Selector, flow.Stack.Top);
                Assert.False(flow.Selector.CanClose);
                flow.State.Publish(null);
            }
            finally { proof.Release(); }

            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.Same(flow.Owner, Assert.Single(flow.Stack.Items));
            Assert.True(flow.Owner.CanClose);
            Assert.Null(vm.ErrorMessage);
            const string expected = "Siparişler bağlanmadı. Satış senkronu, oturum veya müşteri değişti. Yeniden kaydedip siparişleri seçin.";
            Assert.Equal(expected, flow.Shell.SalesPushWarning);
            Assert.Equal(SalesCommandKinds.AttachShipment, Assert.Single(server.CommandCalls).Command.Kind);
            Assert.Null(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Null(flow.Bed.LabelRepo.GetById(SalesEditTestBed.N(flow.Order))!.ShipmentId);
            Assert.False(flow.Bed.Customers.GetById(SalesEditTestBed.N(flow.Customer))!.RecipientPaysActive);
            Assert.Empty(server.Faults);
            flow.Shell.DismissSalesPushWarningCommand.Execute(null);
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Null(flow.Shell.SalesPushWarning);
        }, directive, proof: true);

    [Theory]
    [InlineData(null, false)]
    [InlineData("Alıcı Ödemeli", false)]
    [InlineData("Kargo Beklesin", true)]
    public Task Bayat_baglamada_liste_gosterilemezse_kabuk_bir_kez_uyarilir(string? directive, bool proofFails) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            server.MutateOrder(flow.Order, row => row with { Price = 145m });
            var parent = flow.Stack.Items[0];
            var reply = server.Hold(FakeSalesServer.SalesCommands);
            try
            {
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => reply.Arrived.IsCompleted));
                Assert.False(flow.Selector.CanClose);
                Assert.Equal(directive is null, flow.Owner.CanClose);
                if (directive is null)
                {
                    flow.ForceCloseSelector();
                    flow.Payments.SelectedTabIndex = 0;
                    Assert.True(flow.Payments.IsHavalelerActive);
                    flow.State.Publish(flow.State.CurrentBankState);
                }
                else if (proofFails)
                {
                    server.EnqueueStatus(FakeSalesServer.ManualShipmentCandidates, 503);
                    var proof = server.Hold(FakeSalesServer.ManualShipmentCandidates);
                    try
                    {
                        reply.Release();
                        Assert.True(WpfWait.Until(() => proof.Arrived.IsCompleted));
                        flow.Stack.ShowAsync("Üst çekmece", _ => new Grid());
                    }
                    finally { proof.Release(); }
                }
                else
                {
                    parent.Close(false);
                    Assert.Empty(flow.Stack.Items);
                    Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
                }
                Assert.Null(flow.Shell.SalesPushWarning);
            }
            finally { reply.Release(); }

            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            var expected = proofFails
                ? "Siparişler bağlanmadı. Sipariş adayları sunucudan doğrulanamadı. Bağlantıyı kontrol edip yeniden kaydedin."
                : "Siparişler değiştiği için bağlanmadı. Güncel listeyi açıp yeniden seçin.";
            Assert.Equal(expected, flow.Shell.SalesPushWarning);
            Assert.Equal(SalesCommandKinds.AttachShipment, Assert.Single(server.CommandCalls).Command.Kind);
            Assert.Null(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Null(flow.Bed.LabelRepo.GetById(SalesEditTestBed.N(flow.Order))!.ShipmentId);
            Assert.False(flow.Bed.Customers.GetById(SalesEditTestBed.N(flow.Customer))!.RecipientPaysActive);
            Assert.Empty(server.Faults);
            flow.Shell.DismissSalesPushWarningCommand.Execute(null);
            if (directive is null)
            {
                Assert.Same(flow.Owner, flow.Stack.Top);
                Assert.True(flow.Payments.IsHavalelerActive);
                flow.Payments.SelectedTabIndex = 1;
                ThemeTestHost.Pump();
                Assert.Null(vm.ErrorMessage);
                Assert.Null(flow.Shell.SalesPushWarning);
            }
            if (!parent.Completion.IsCompleted) parent.Close(false);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            ThemeTestHost.Pump();
            Assert.Null(flow.Shell.SalesPushWarning);
        }, directive, withParent: true, proof: proofFails);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task Ortulu_bayat_secim_gorunurluk_beklemeden_bir_kez_bildirilir(bool page, bool replaceCover) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            server.MutateOrder(flow.Order, row => row with { Price = 145m });
            var parent = flow.Stack.Items[0];
            var reads = server.SalesRequestCount;
            var reply = server.Hold(FakeSalesServer.SalesCommands);
            Task cover;
            try
            {
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => reply.Arrived.IsCompleted));
                cover = page
                    ? flow.Shell.Pages!.ShowAsync("history", "Yayın Geçmişi", _ => new Grid())
                    : flow.Stack.ShowAsync("Müşteriler", _ => new Grid());
            }
            finally { reply.Release(); }

            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.False(cover.IsCompleted);
            Assert.Equal(reads + 1, server.SalesRequestCount);
            Assert.Empty(server.Faults);
            Assert.True(flow.Selector.Completion.IsCompleted);
            Assert.False(Assert.IsType<ShipmentOrderSelectionViewModel>(flow.Selection.DataContext).IsStale);
            Assert.Null(vm.ErrorMessage);
            Assert.Equal("Siparişler değiştiği için bağlanmadı. Güncel listeyi açıp yeniden seçin.",
                flow.Shell.SalesPushWarning);
            Assert.Null(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Equal(SalesCommandKinds.AttachShipment, Assert.Single(server.CommandCalls).Command.Kind);
            flow.Shell.DismissSalesPushWarningCommand.Execute(null);
            Assert.True(page ? flow.Shell.Pages!.Back() : flow.Stack.CloseTop());
            if (replaceCover)
            {
                var next = flow.Stack.ShowAsync("İkinci çekmece", _ => new Grid());
                ThemeTestHost.Pump();
                Assert.False(next.IsCompleted);
                Assert.Equal("İkinci çekmece", flow.Stack.Top!.Title);
                Assert.True(flow.Stack.CloseTop());
            }
            Assert.Same(flow.Owner, flow.Stack.Top);
            parent.Close(false);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Empty(flow.Stack.Items);
            Assert.Single(server.CommandCalls);
            Assert.Null(flow.Shell.SalesPushWarning);
        }, withParent: true, proof: true);

    [Fact]
    public Task Adaylar_dogrulanirken_ust_cekmece_acilirsa_bayat_liste_gosterilmez() =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            server.MutateOrder(flow.Order, row => row with { Price = 145m });
            server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200, JsonSerializer.Serialize(new
            {
                canSuggestSelection = true,
                orders = new[] { new { orderId = flow.Order, version = server.Order(flow.Order)!.Version,
                    sessionId = flow.Session, paidRequest = false } },
            }));
            var proof = server.Hold(FakeSalesServer.ManualShipmentCandidates);
            Task<bool> cover;
            Drawer top;
            try
            {
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => proof.Arrived.IsCompleted));
                cover = flow.Stack.ShowAsync("Müşteriler", _ => new Grid());
                top = flow.Stack.Top!;
            }
            finally { proof.Release(); }

            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.False(Assert.IsType<ShipmentOrderSelectionViewModel>(flow.Selection.DataContext).IsStale);
            flow.State.Publish(null);
            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.Same(top, flow.Stack.Top);
            Assert.False(cover.IsCompleted);
            Assert.Null(vm.ErrorMessage);
            Assert.Equal("Siparişler değiştiği için bağlanmadı. Güncel listeyi açıp yeniden seçin.", flow.Shell.SalesPushWarning);
            Assert.Single(server.CommandCalls);
            Assert.Null(server.Order(flow.Order)!.Row.ShipmentId);
            flow.Shell.DismissSalesPushWarningCommand.Execute(null);
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Stack.Top == flow.Owner));
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Null(flow.Shell.SalesPushWarning);
        }, proof: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Normal_baglama_kapsami_gecersizlesince_ustteki_bagimsiz_cekmece_kapanmaz(bool recover) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            var reply = server.Hold(FakeSalesServer.SalesCommands);
            Task<bool> cover;
            Drawer top;
            try
            {
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => reply.Arrived.IsCompleted));
                cover = flow.Stack.ShowAsync("Müşteriler", _ => new Grid());
                top = flow.Stack.Top!;
                var observed = flow.State.CurrentBankState;
                flow.State.Publish(null);
                ThemeTestHost.Pump();
                Assert.Same(top, flow.Stack.Top);
                Assert.False(cover.IsCompleted);
                Assert.False(flow.Selector.Completion.IsCompleted);
                Assert.Null(vm.ErrorMessage);
                if (recover) flow.State.Publish(observed);
            }
            finally { reply.Release(); }

            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            ThemeTestHost.Pump();
            Assert.Same(top, flow.Stack.Top);
            Assert.False(cover.IsCompleted);
            Assert.True(flow.Owner.Completion.IsCompletedSuccessfully);
            Assert.True(flow.Owner.Completion.Result);
            Assert.Single(server.CommandCalls);
            Assert.NotNull(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Equal(recover, flow.Bed.LabelRepo.GetById(SalesEditTestBed.N(flow.Order))!.ShipmentId is not null);
            Assert.Null(vm.ErrorMessage);
            Assert.Equal(recover ? null : "Siparişler bağlandı. Satış senkronu, oturum veya müşteri değişti. Kargo durumunu dosyadan kontrol edin.",
                flow.Shell.SalesPushWarning);
            flow.Shell.DismissSalesPushWarningCommand.Execute(null);
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Empty(flow.Stack.Items);
            Assert.Null(flow.Shell.SalesPushWarning);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task Gec_gelen_esik_sorusu_bagimsiz_gorunumun_onune_gecmez(bool page, bool forceClose) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var parent = flow.Stack.Items[0];
            Task? cover = null;
            // Bağlama tamamlanıp seçici kapanırken operatör başka bir görünüme geçti.
            flow.Selector.Closed += closed =>
            {
                cover = page
                    ? flow.Shell.Pages!.ShowAsync("history", "Yayın Geçmişi", _ => new Grid())
                    : flow.Stack.ShowAsync("Müşteriler", _ => new Grid());
            };
            Click(flow.Attach);
            Assert.True(WpfWait.Until(() => flow.Selector.Completion.IsCompleted));
            ThemeTestHost.Pump();
            Assert.NotNull(cover);
            Assert.False(cover!.IsCompleted);
            Assert.Equal(page ? parent.Title : "Müşteriler", flow.Stack.Top!.Title);
            Assert.False(vm.IsSaving);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.True(flow.Owner.Completion.Result);
            Assert.Null(vm.ErrorMessage);
            Assert.Equal("Siparişler bağlandı. Ücretsiz kargo kararını kargo dosyasından verin.", flow.Shell.SalesPushWarning);
            flow.Shell.DismissSalesPushWarningCommand.Execute(null);
            flow.Bed.LicenseShipping(200m, 60m, version: 2);
            if (!forceClose)
            {
                Assert.True(page ? flow.Shell.Pages!.Back() : flow.Stack.CloseTop());
                var next = flow.Stack.ShowAsync("İkinci çekmece", _ => new Grid());
                ThemeTestHost.Pump();
                Assert.False(next.IsCompleted);
                Assert.Equal("İkinci çekmece", flow.Stack.Top!.Title);
                Assert.True(flow.Stack.CloseTop());
                Assert.Same(parent, Assert.Single(flow.Stack.Items));
            }
            parent.Close(false);
            Assert.Empty(flow.Stack.Items);
            Assert.True(cover.IsCompletedSuccessfully);
            Assert.Equal(SalesCommandKinds.AttachShipment, Assert.Single(flow.Bed.Server.CommandCalls).Command.Kind);
            Assert.NotNull(flow.Bed.Server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Null(flow.Shell.SalesPushWarning);
        }, withParent: true, threshold: 100m);

    [Fact]
    public Task Esik_metni_degerlendirme_ile_ayni_surumu_kullanir() =>
        WithSelection(flow =>
        {
            var server = flow.Bed.Server;
            var vm = flow.Payments.ManualEntry;
            var first = Assert.IsType<ShipmentOrderSelectionViewModel>(flow.Selection.DataContext);
            Assert.Equal(60m, first.ShippingFee);
            flow.Bed.LicenseShipping(500m, 60m, version: 2);
            Click(flow.Attach);
            Assert.True(WpfWait.Until(() => flow.Selection.DataContext is ShipmentOrderSelectionViewModel { IsStale: true }));
            var updated = Assert.IsType<ShipmentOrderSelectionViewModel>(flow.Selection.DataContext);
            Assert.False(updated.CanSubmit);
            Assert.Null(updated.PreMarkNotice);
            Assert.Empty(server.CommandCalls);

            Click(Assert.IsType<Button>(flow.Selection.FindName("SelectAllButton")));
            Assert.Equal(700m, updated.ProductTotal);
            Assert.Equal(0m, updated.ShippingFee);
            Click(flow.Attach);
            Assert.True(WpfWait.Until(() => flow.Stack.Top?.Content is ShipmentThresholdDrawer));
            var drawer = Assert.IsType<ShipmentThresholdDrawer>(flow.Stack.Top!.Content);
            var question = Assert.IsType<ShipmentThresholdDialogViewModel>(drawer.DataContext);
            Assert.Equal(700m, question.CumulativeAmount);
            Assert.Equal(500m, question.FreeShippingThreshold);
            Assert.Equal("500,00 TL", question.ThresholdText);
            Click(FindButton(drawer, "Evet, Kargolansın"));
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Equal(new[] { "attach-shipment", "shipment-decision" }, server.CommandCalls.Select(c => c.Command.Kind));
            var file = Assert.IsType<Guid>(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Equal("shipped", server.Shipment(file)!.Row.Status);
            Assert.Null(vm.ShipmentWarning);
        }, proof: true, threshold: 1000m, price: 700m);

    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    [InlineData(150)]
    public Task Esik_uygunlugu_ve_gosterim_secici_kapanirken_guncellenen_ayari_kullanir(int threshold) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            flow.Selector.Closed += _ => flow.Bed.LicenseShipping(threshold, 60m, version: 2);
            Click(flow.Attach);
            Assert.True(WpfWait.Until(() => !vm.IsSaving || flow.Stack.Top?.Content is ShipmentThresholdDrawer));
            if (threshold == 150)
            {
                var drawer = Assert.IsType<ShipmentThresholdDrawer>(flow.Stack.Top!.Content);
                var question = Assert.IsType<ShipmentThresholdDialogViewModel>(drawer.DataContext);
                Assert.Equal(150m, question.FreeShippingThreshold);
                Assert.Equal(150m, question.CumulativeAmount);
                Assert.True(flow.Stack.CloseTop());
            }
            else Assert.False(vm.IsSaving);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.True(flow.Owner.Completion.Result);
            Assert.Empty(flow.Stack.Items);
            Assert.Null(vm.ErrorMessage);
            Assert.Null(vm.ShipmentWarning);
            Assert.Null(flow.Shell.SalesPushWarning);
            var server = flow.Bed.Server;
            Assert.Equal(SalesCommandKinds.AttachShipment, Assert.Single(server.CommandCalls).Command.Kind);
            var shipment = Assert.IsType<Guid>(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Equal("pending", server.Shipment(shipment)!.Row.Status);
        }, threshold: 100m);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BS1_Kalp_atisi_kesilince_acik_soru_ve_isaretli_siparis_korunur(bool directive) =>
        WithSelection(flow =>
        {
            var form = flow.Payments.ManualEntry;
            if (directive)
            {
                Assert.True(flow.Stack.CloseTop());
                Assert.True(WpfWait.Until(() => !form.IsSaving));
                form.AmountText = "150";
                Click(FindButton(flow.Form, "Kaydet"));
            }
            var drawer = flow.Stack.Top!;
            var action = directive
                ? FindButton(Assert.IsType<ShipmentDirectiveDrawer>(drawer.Content), "Alıcı Ödemeli")
                : flow.Attach;
            var selection = directive ? null : Assert.IsType<ShipmentOrderSelectionViewModel>(flow.Selection.DataContext);
            flow.Tour(fail: true);
            Assert.True(WpfWait.Until(() => !action.IsEnabled || drawer.Completion.IsCompleted));
            Assert.False(drawer.Completion.IsCompleted);
            Assert.False(action.IsEnabled);
            Assert.True(form.IsSaving);
            Assert.Null(form.ErrorMessage);
            Assert.Empty(flow.Bed.Server.CommandCalls);

            flow.Tour(fail: false);
            Assert.True(WpfWait.Until(() => action.IsEnabled));
            Assert.Same(drawer, flow.Stack.Top);
            if (selection is not null)
            {
                Assert.Same(selection, flow.Selection.DataContext);
                Assert.True(selection.AreAllSelected);
            }
            Click(action);
            if (directive)
            {
                Assert.True(WpfWait.Until(() => flow.Stack.Top?.Content is ShipmentOrderSelectionDrawer));
                Assert.True(flow.Stack.CloseTop());
                Assert.True(WpfWait.Until(() => !form.IsSaving));
                Assert.Empty(flow.Bed.Server.CommandCalls);
                Assert.True(flow.Stack.CloseTop());
            }
            else
            {
                Assert.True(WpfWait.Until(() => !form.IsSaving));
                Assert.Equal(SalesCommandKinds.AttachShipment, Assert.Single(flow.Bed.Server.CommandCalls).Command.Kind);
            }
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Null(flow.Shell.SalesPushWarning);
        }, heartbeat: true);

    [Fact]
    public Task BS11_05_Banka_sayaci_okunamayan_basarili_tur_isaretleri_korur() =>
        WithSelection(flow =>
        {
            var server = flow.Bed.Server;
            var before = server.Bank;
            server.Bank = null;
            server.BankCountFailed = true;
            flow.Tour(fail: false);
            Assert.True(WpfWait.Until(() => flow.Selector.Completion.IsCompleted || !flow.Attach.IsEnabled));
            Assert.False(flow.Selector.Completion.IsCompleted);
            Assert.False(flow.Attach.IsEnabled);
            Assert.True(Assert.IsType<ShipmentOrderSelectionViewModel>(flow.Selection.DataContext).AreAllSelected);
            Assert.Empty(server.CommandCalls);
            server.BankCountFailed = false;
            server.Bank = before;
            flow.Tour(fail: false);
            Assert.True(WpfWait.Until(() => flow.Attach.IsEnabled));
            Assert.Same(flow.Selector, flow.Stack.Top);
            Click(flow.Attach);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Single(server.CommandCalls);
        }, heartbeat: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BS11_07_Yenilemede_bayatlayan_secim_ayni_surumle_acik_onay_bekler(bool versionChanged) =>
        WithSelection(flow =>
        {
            var bed = flow.Bed;
            var server = bed.Server;
            var scope = flow.State.CurrentBankState!;
            var auth = new AuthRecord(scope.AccountId, "", "", Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.AddHours(1));
            bed.Api.GetBankAuthSnapshot = () => (auth, scope.AuthGeneration);
            bed.Api.StartBankRetry = (generation, send) => generation == scope.AuthGeneration ? send(auth) : null;
            bed.Api.OnSessionUnauthorized = async (_, _, ct) =>
            {
                server.EnqueueStatus(FakeSalesServer.State, 503);
                Assert.Equal(SalesStateTourOutcome.Failed, await flow.Heartbeat!.TourOnceAsync(ct));
                auth = auth with { Token = Guid.NewGuid().ToString("N") };
                return auth.Token;
            };
            server.EnqueueStatus(FakeSalesServer.Commands, 401);
            Click(flow.Attach);
            Assert.True(WpfWait.Until(() => flow.Selector.Completion.IsCompleted
                || flow.Selection.DataContext is ShipmentOrderSelectionViewModel { ObservationStale: true, Result: null }));
            Assert.Single(server.CommandCalls);
            Assert.False(flow.Selector.Completion.IsCompleted);
            Assert.False(flow.Attach.IsEnabled);
            Assert.True(Assert.IsType<ShipmentOrderSelectionViewModel>(flow.Selection.DataContext).AreAllSelected);
            if (versionChanged)
                bed.Exec("UPDATE Label SET ServerVersion = ServerVersion + 1 WHERE Id = @id",
                    new { id = SalesEditTestBed.N(flow.Order) });
            flow.Tour(fail: false);
            Assert.True(WpfWait.Until(() => flow.Selection.DataContext is ShipmentOrderSelectionViewModel { ObservationStale: false }));
            Assert.Single(server.CommandCalls);
            Assert.Same(flow.Selector, flow.Stack.Top);
            if (versionChanged)
            {
                Assert.True(WpfWait.Until(() => flow.Selection.DataContext is ShipmentOrderSelectionViewModel { AreAllSelected: false }));
                Assert.False(flow.Attach.IsEnabled);
                Assert.True(flow.Stack.CloseTop());
                Assert.True(WpfWait.Until(() => !flow.Payments.ManualEntry.IsSaving));
                Assert.True(flow.Stack.CloseTop());
                Assert.Single(server.CommandCalls);
            }
            else
            {
                Assert.True(WpfWait.Until(() => flow.Attach.IsEnabled));
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
                Assert.Equal(2, server.CommandCalls.Count);
                Assert.NotNull(server.Order(flow.Order)!.Row.ShipmentId);
            }
        }, heartbeat: true);

    [Fact]
    public Task BS11_08_Karar_uygulanip_ayna_okunamazsa_isaret_uyarisi_verilir()
    {
        DekontShipmentCommandTests.ModeReads? mirror = null;
        return WithSelection(flow =>
        {
            var server = flow.Bed.Server;
            server.DuringPush = endpoint =>
            {
                if (endpoint == FakeSalesServer.SalesCommands && server.CommandCalls.Count == 2)
                    mirror!.FailNext = true;
            };
            Click(flow.Attach);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            var shipment = Assert.IsType<Guid>(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Equal("recipientpays", server.Shipment(shipment)!.Row.Status);
            Assert.False(mirror!.FailNext);
            Assert.False(flow.Bed.Customers.GetById(SalesEditTestBed.N(flow.Customer))!.RecipientPaysActive);
            Assert.Contains("Alıcı ödemeli işareti yazılamadı. Masaüstünden kontrol edin.", flow.Shell.SalesPushWarning);
        }, "Alıcı Ödemeli", heartbeat: true, shipmentRepo: bed =>
            new ShipmentRepository(mirror = new DekontShipmentCommandTests.ModeReads(bed.Db)));
    }

    [Fact]
    public Task BS1_Kesintiden_sonra_banka_kapanmissa_eski_secim_kullanilmaz() =>
        WithSelection(flow =>
        {
            flow.Tour(fail: true);
            Assert.True(WpfWait.Until(() => !flow.Attach.IsEnabled));
            flow.Bed.Server.Bank = null;
            flow.Tour(fail: false);
            Assert.True(WpfWait.Until(() => !flow.Payments.ManualEntry.IsSaving));
            Assert.Same(flow.Owner, Assert.Single(flow.Stack.Items));
            Assert.Contains("değişti", flow.Payments.ManualEntry.ErrorMessage);
            Assert.Empty(flow.Bed.Server.CommandCalls);
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
        }, heartbeat: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BS1_Alici_odemeli_kararindan_sonraki_503_yerel_isareti_kaybettirmez(bool beforeReply) =>
        WithSelection(flow =>
        {
            var server = flow.Bed.Server;
            if (beforeReply)
            {
                var attach = server.Hold(FakeSalesServer.SalesCommands);
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => attach.Arrived.IsCompleted));
                var decision = server.Hold(FakeSalesServer.SalesCommands);
                attach.Release();
                try
                {
                    Assert.True(WpfWait.Until(() => decision.Arrived.IsCompleted));
                    flow.Tour(fail: true);
                }
                finally { decision.Release(); }
            }
            else
            {
                flow.Selector.Closed += _ => flow.Tour(fail: true);
                Click(flow.Attach);
            }
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            var shipment = Assert.IsType<Guid>(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Equal("recipientpays", server.Shipment(shipment)!.Row.Status);
            Assert.True(flow.Bed.Customers.GetById(SalesEditTestBed.N(flow.Customer))!.RecipientPaysActive);
            Assert.Null(flow.Shell.SalesPushWarning);
        }, "Alıcı Ödemeli", heartbeat: true);

    [Theory]
    [InlineData("Kargo Beklesin")]
    [InlineData("Alıcı Ödemeli")]
    public Task On_yonerge_uygulandiktan_sonra_kapsam_kaybolursa_yeniden_kayit_onerilmez(string directive) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            flow.Selector.Closed += _ => flow.State.Publish(null);
            Click(flow.Attach);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.True(flow.Owner.Completion.Result);
            Assert.Null(vm.ErrorMessage);
            const string changed = "Siparişler bağlandı. Satış senkronu, oturum veya müşteri değişti. Kargo durumunu dosyadan kontrol edin.";
            Assert.Equal(directive == "Alıcı Ödemeli"
                ? changed + " Alıcı ödemeli işareti yazılamadı. Masaüstünden kontrol edin."
                : changed, flow.Shell.SalesPushWarning);
            Assert.False(flow.Bed.Customers.GetById(SalesEditTestBed.N(flow.Customer))!.RecipientPaysActive);
            var server = flow.Bed.Server;
            Assert.Equal(new[] { SalesCommandKinds.AttachShipment, SalesCommandKinds.ShipmentDecision },
                server.CommandCalls.Select(call => call.Command.Kind));
            var shipment = Assert.IsType<Guid>(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Equal(directive == "Alıcı Ödemeli" ? "recipientpays" : "held", server.Shipment(shipment)!.Row.Status);
            Assert.Empty(flow.Stack.Items);
        }, directive);

    [Theory]
    [InlineData(null)]
    [InlineData("Alıcı Ödemeli")]
    public Task Ortulu_baglamada_gecici_mod_okuma_hatasi_basariyi_kabuk_uyarisina_cevirmez(string? directive) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            var reply = server.Hold(FakeSalesServer.SalesCommands);
            Task<bool> cover;
            try
            {
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => reply.Arrived.IsCompleted));
                cover = flow.Stack.ShowAsync("Müşteriler", _ => new Grid());
                flow.ModeReads.FailNext = true;
                flow.State.Publish(flow.State.CurrentBankState);
                Assert.False(flow.ModeReads.FailNext);
                Assert.False(flow.Selector.Completion.IsCompleted);
                Assert.False(flow.Selector.CanClose);
            }
            finally { reply.Release(); }

            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.True(flow.Owner.Completion.Result);
            Assert.False(cover.IsCompleted);
            Assert.Null(vm.ErrorMessage);
            Assert.Null(vm.ShipmentWarning);
            Assert.Null(flow.Shell.SalesPushWarning);
            Assert.NotNull(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Equal(directive is null ? 1 : 2, server.CommandCalls.Count);
            Assert.True(flow.Stack.CloseTop());
            Assert.Empty(flow.Stack.Items);
            Assert.Null(flow.Shell.SalesPushWarning);
        }, directive);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Yonerge_sorusunda_suren_mod_okuma_hatasi_yalniz_bir_yerde_gosterilir(bool covered) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            vm.AmountText = "150";
            Click(FindButton(flow.Form, "Kaydet"));
            var question = flow.Stack.Top!;
            Assert.IsType<ShipmentDirectiveDrawer>(question.Content);
            var cover = covered ? flow.Stack.ShowAsync("Müşteriler", _ => new Grid()) : null;

            flow.ModeReads.Unavailable = true;
            flow.State.Publish(flow.State.CurrentBankState);
            Assert.True(question.Completion.IsCompletedSuccessfully);
            Assert.False(question.Completion.Result);
            Assert.True(WpfWait.Until(() => !vm.IsSaving));

            const string reason = SalesCommandMessages.ManualShipmentModeUnreadable;
            Assert.Equal(covered ? "Siparişler bağlanmadı. " + reason : null, flow.Shell.SalesPushWarning);
            Assert.Equal(covered ? null : reason, vm.ErrorMessage);
            // Aynı hata kayıt bittikten sonraki bildirimde de sürüyor.
            flow.State.Publish(flow.State.CurrentBankState);
            flow.ModeReads.Unavailable = false;
            Assert.Equal(covered ? "Siparişler bağlanmadı. " + reason : null, flow.Shell.SalesPushWarning);
            Assert.Equal(covered ? null : reason, vm.ErrorMessage);
            if (covered)
            {
                Assert.False(cover!.IsCompleted);
                flow.Shell.DismissSalesPushWarningCommand.Execute(null);
                Assert.True(flow.Stack.CloseTop());
                ThemeTestHost.Pump();
                Assert.Null(vm.ErrorMessage);
            }
            Assert.Same(flow.Owner, Assert.Single(flow.Stack.Items));
            Assert.Empty(flow.Bed.Server.CommandCalls);
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Null(flow.Shell.SalesPushWarning);
        });

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public Task Kapsam_kaybinda_acik_kargo_sorusu_iptal_edilir_gec_cevap_komut_gondermez(
        bool threshold, bool covered, bool modeReadFails) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            if (threshold)
            {
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => flow.Stack.Top?.Content is ShipmentThresholdDrawer));
            }
            else
            {
                Assert.True(flow.Stack.CloseTop());
                Assert.True(WpfWait.Until(() => !vm.IsSaving));
                vm.AmountText = "150";
                Click(FindButton(flow.Form, "Kaydet"));
                Assert.IsType<ShipmentDirectiveDrawer>(flow.Stack.Top!.Content);
            }

            var question = flow.Stack.Top!;
            var answer = FindButton(Assert.IsAssignableFrom<DependencyObject>(question.Content),
                threshold ? "Evet, Kargolansın" : "Alıcı Ödemeli");
            var cover = covered ? flow.Stack.ShowAsync("Müşteriler", _ => new Grid()) : null;
            var top = flow.Stack.Top;
            var scope = flow.State.CurrentBankState;
            if (modeReadFails)
            {
                // Kapsam ayrıca doğrulanabiliyorsa tek okumadaki hata soruyu iptal etmez.
                flow.ModeReads.FailNext = true;
                flow.State.Publish(scope);
                Assert.False(flow.ModeReads.FailNext);
                Assert.False(question.Completion.IsCompleted);
                Assert.Null(vm.ErrorMessage);
            }
            flow.ModeReads.FailNext = modeReadFails;
            flow.State.Publish(null);
            Assert.False(flow.ModeReads.FailNext);
            Assert.True(question.Completion.IsCompletedSuccessfully);
            Assert.False(question.Completion.Result);
            // Hesap geri gelse ve eski tıklama kuyruğa girmiş olsa bile cevap geçersizdir.
            flow.State.Publish(scope);
            answer.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, answer));
            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            if (covered)
            {
                Assert.Same(top, flow.Stack.Top);
                Assert.False(cover!.IsCompleted);
            }
            const string changed = "Satış senkronu, oturum veya müşteri değişti. Yeniden kaydedip siparişleri seçin.";
            var warning = threshold ? "Siparişler bağlandı. Ücretsiz kargo kararını kargo dosyasından verin."
                : covered ? "Siparişler bağlanmadı. " + changed : null;
            Assert.Equal(warning, flow.Shell.SalesPushWarning);
            Assert.Equal(!threshold && !covered ? changed : null, vm.ErrorMessage);
            flow.Shell.DismissSalesPushWarningCommand.Execute(null);
            if (covered) Assert.True(flow.Stack.CloseTop());
            ThemeTestHost.Pump();
            Assert.DoesNotContain(question, flow.Stack.Items);
            if (threshold)
            {
                Assert.True(flow.Owner.Completion.IsCompletedSuccessfully);
                Assert.True(flow.Owner.Completion.Result);
                Assert.Equal(SalesCommandKinds.AttachShipment, Assert.Single(server.CommandCalls).Command.Kind);
                Assert.NotNull(server.Order(flow.Order)!.Row.ShipmentId);
            }
            else
            {
                Assert.Same(flow.Owner, flow.Stack.Top);
                Assert.Empty(server.CommandCalls);
                Assert.Null(server.Order(flow.Order)!.Row.ShipmentId);
                Assert.True(flow.Stack.CloseTop());
            }
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Empty(flow.Stack.Items);
            Assert.Null(flow.Shell.SalesPushWarning);
        }, threshold: threshold ? 100m : 1000m);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void On_acilan_form_Off_gecisinde_ilk_kaydette_toplu_baglamaz(bool feedNotified)
    {
        using var bed = new SalesEditTestBed();
        var customer = Guid.NewGuid().ToString("N");
        var session = bed.LocalSession(ended: false);
        var first = bed.LocalLabel(session, customer, 150m);
        var second = bed.LocalLabel(session, customer, 100m);
        bed.ModeOn();
        var state = new SelectedManualShipmentTests.BankState
        {
            CurrentBankState = SelectedManualShipmentTests.Observe(bed),
        };
        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var stack = new DrawerStack();
            var vm = new DekontEkleViewModel(bed.Customers, bed.Sessions,
                new PaymentMatcherService(bed.LabelRepo, bed.Shipping), bed.Shipments, bed.Shipping,
                NullLogger<DekontEkleViewModel>.Instance, drawers: stack,
                editor: SelectedManualShipmentTests.CreateRouter(bed, state))
            {
                CustomerPlatform = "tiktok", CustomerUsername = bed.Customers.GetById(customer)!.Username,
                AmountText = "150",
            };
            using var harness = MainShellTestHarness.Build(drawers: stack, bankStateSource: state,
                gelenOdemelerFactory: _ => new GelenOdemelerViewModel(vm));
            var opening = harness.Vm.OpenDekontEkleCommand.ExecuteAsync(null);
            var view = Assert.IsType<GelenOdemelerDrawer>(stack.Top!.Content);
            var window = WpfWait.OffScreenWindow(new DrawerHost { DataContext = stack }, 400, 740);
            try
            {
                var manual = Assert.IsType<TabItem>(view.FindName("ManualEntryTab"));
                manual.IsSelected = true;
                var form = Assert.IsType<DekontEkleDrawer>(manual.Content);
                ThemeTestHost.Pump();
                var warning = Assert.Single(VisualChildren<TextBlock>(form),
                    text => text.Text == "Mod kapalı: müşterinin bütün ödenmemiş siparişleri bağlanır.");
                var save = FindButton(form, "Kaydet");
                Assert.False(warning.IsVisible);
                // Banka bildirimi, yerel kapatma turundan önce işlendi.
                state.Publish(null);
                ThemeTestHost.Pump();
                Assert.False(warning.IsVisible);
                Assert.False(new SalesFeedRepository(bed.Db).ApplyModeOff(200, bed.Envelope.ReplicaId!.Value).Busy);
                if (feedNotified)
                {
                    harness.Vm.ApplySalesChanged(new SalesChangedEventArgs([], [], []));
                    Assert.True(WpfWait.Until(() => warning.IsVisible));
                }

                var before = bed.Snapshot();
                Click(save);
                Assert.True(WpfWait.Until(() => !vm.IsSaving));
                Assert.False(opening.IsCompleted);
                Assert.Same(view, Assert.Single(stack.Items).Content);
                Assert.True(WpfWait.Until(() => warning.IsVisible));
                Assert.Contains("yeniden", vm.ErrorMessage);
                Assert.Equal(before, bed.Snapshot());
                Assert.Null(bed.LabelRepo.GetById(first)!.ShipmentId);
                Assert.Null(bed.LabelRepo.GetById(second)!.ShipmentId);

                Click(save);
                Assert.True(WpfWait.Until(() => opening.IsCompletedSuccessfully));
                var shipment = bed.LabelRepo.GetById(first)!.ShipmentId;
                Assert.NotNull(shipment);
                Assert.Equal(shipment, bed.LabelRepo.GetById(second)!.ShipmentId);
                Assert.Equal(0, bed.Scalar<int>("SELECT COUNT(*) FROM Payment"));
                Assert.Empty(bed.Server.CommandCalls);
                Assert.Null(harness.Vm.SalesPushWarning);
            }
            finally { window.Close(); }
        });
        Assert.True(error is null, error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Secici_acikken_mod_kapanirsa_secim_atilir_ve_form_yenilenir(bool feedNotified) =>
        WithSelection(flow =>
        {
            var bed = flow.Bed;
            var customer = SalesEditTestBed.N(flow.Customer);
            var session = bed.LocalSession(ended: false);
            var label = bed.LocalLabel(session, customer, 100m);
            Assert.False(new SalesFeedRepository(bed.Db).ApplyModeOff(200, bed.Envelope.ReplicaId!.Value).Busy);
            if (feedNotified) flow.Shell.ApplySalesChanged(new SalesChangedEventArgs([], [], []));
            else Click(flow.Attach);

            var vm = flow.Payments.ManualEntry;
            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.Same(flow.Owner, Assert.Single(flow.Stack.Items));
            Assert.True(vm.ShowLocalAttachWarning);
            Assert.Contains("bütün ödenmemiş siparişlerini", vm.ErrorMessage);
            Assert.Null(bed.LabelRepo.GetById(label)!.ShipmentId);
            Assert.Empty(bed.Server.CommandCalls);

            Click(FindButton(flow.Form, "Kaydet"));
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.NotNull(bed.LabelRepo.GetById(label)!.ShipmentId);
            Assert.Empty(bed.Server.CommandCalls);
            Assert.Null(flow.Shell.SalesPushWarning);
        });

    [Theory]
    [InlineData("alıcı öder", 60, 40)]
    [InlineData("bildirim", 60, 40)]
    [InlineData("ücret", 100, 40)]
    [InlineData("eşik", 60, 60)]
    [InlineData("oturum yenileme", 60, 40)]
    [InlineData("son kapsam okuması", 60, 40)]
    public Task Ucret_hesabi_degisen_secim_yeniden_onaylanmadan_baglanmaz(
        string change, int fee, int shortBy) =>
        WithSelection(flow =>
        {
            var bed = flow.Bed;
            var server = bed.Server;
            var first = Assert.IsType<ShipmentOrderSelectionViewModel>(flow.Selection.DataContext);
            Assert.True(first.AreAllSelected);
            Assert.True(first.Difference >= 0m);
            void ClearFlag() => bed.Customers.SetRecipientPaysActive(SalesEditTestBed.N(flow.Customer), false);
            var retry = change == "oturum yenileme";
            var duringScope = change == "son kapsam okuması";
            if (retry || duringScope)
            {
                server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200, JsonSerializer.Serialize(new
                {
                    canSuggestSelection = true,
                    orders = new[] { new { orderId = flow.Order, version = server.Order(flow.Order)!.Version,
                        sessionId = flow.Session, paidRequest = false } },
                }));
            }
            if (duringScope)
            {
                // UI denetimleri bittikten sonra, gönderim iş parçacığındaki kapsam okumasının içinde değişsin.
                var dispatcher = flow.Selection.Dispatcher;
                flow.State.BeforeRead = () =>
                {
                    if (dispatcher.CheckAccess()) return;
                    flow.State.BeforeRead = null;
                    ClearFlag();
                };
            }
            else if (retry)
            {
                server.EnqueueStatus(FakeSalesServer.Commands, 401);
                var scope = flow.State.CurrentBankState!;
                var auth = new AuthRecord(scope.AccountId, "", "", Guid.NewGuid().ToString("N"),
                    DateTimeOffset.UtcNow.AddHours(1));
                bed.Api.GetBankAuthSnapshot = () => (auth, scope.AuthGeneration);
                bed.Api.StartBankRetry = (generation, send) => generation == scope.AuthGeneration ? send(auth) : null;
                bed.Api.OnSessionUnauthorized = (_, _, _) =>
                {
                    ClearFlag();
                    auth = auth with { Token = Guid.NewGuid().ToString("N") };
                    return Task.FromResult<string?>(auth.Token);
                };
            }
            else if (change is "alıcı öder" or "bildirim") ClearFlag();
            else bed.LicenseShipping(1000m, fee, version: 2);

            if (change == "bildirim") flow.State.Publish(flow.State.CurrentBankState);
            else Click(flow.Attach);
            Assert.True(WpfWait.Until(() => flow.Selection.DataContext is ShipmentOrderSelectionViewModel { IsStale: true }
                || !flow.Payments.ManualEntry.IsSaving));
            Assert.Same(flow.Selector, flow.Stack.Top);
            var refreshed = Assert.IsType<ShipmentOrderSelectionViewModel>(flow.Selection.DataContext);
            Assert.NotSame(first, refreshed);
            if (duringScope) Assert.Null(flow.State.BeforeRead);
            Assert.Null(refreshed.PreMarkNotice);
            Assert.Equal((decimal)shortBy, refreshed.ShortBy);
            Assert.False(refreshed.CanSubmit);
            Assert.False(Assert.Single(Assert.Single(refreshed.Groups).Products).IsSelected);
            Assert.Equal(retry ? 1 : 0, server.CommandCalls.Count);
            Assert.Null(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Null(bed.LabelRepo.GetById(SalesEditTestBed.N(flow.Order))!.ShipmentId);
            Assert.Empty(bed.Pending.List());

            Click(Assert.IsType<Button>(flow.Selection.FindName("SelectAllButton")));
            Assert.Equal((decimal)fee, refreshed.ShippingFee);
            Assert.Equal(-(decimal)shortBy, refreshed.Difference);
            Click(flow.Attach);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Equal(retry ? 2 : 1, server.CommandCalls.Count);
            Assert.Equal(flow.Order, Assert.Single(server.CommandCalls.Last().Command.Expected!)!.OrderId);
            Assert.NotNull(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.Empty(server.Faults);
            Assert.Null(flow.Shell.SalesPushWarning);
        }, proof: true, threshold: change == "eşik" ? 100m : 1000m,
            recipientPays: change is "alıcı öder" or "bildirim" or "oturum yenileme" or "son kapsam okuması");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Ortulu_secicide_ucret_bildirimi_listeyi_hemen_yeniler(bool page) =>
        WithSelection(flow =>
        {
            var first = Assert.IsType<ShipmentOrderSelectionViewModel>(flow.Selection.DataContext);
            Assert.True(first.AreAllSelected);
            var reads = flow.Bed.Server.SalesRequestCount;
            Task cover = page
                ? flow.Shell.Pages!.ShowAsync("history", "Yayın Geçmişi", _ => new Grid())
                : flow.Stack.ShowAsync("Müşteriler", _ => new Grid());
            var top = flow.Stack.Top;
            flow.Bed.Customers.SetRecipientPaysActive(SalesEditTestBed.N(flow.Customer), false);
            flow.State.Publish(flow.State.CurrentBankState);

            Assert.True(WpfWait.Until(() => flow.Selection.DataContext is ShipmentOrderSelectionViewModel { IsStale: true }));
            var current = Assert.IsType<ShipmentOrderSelectionViewModel>(flow.Selection.DataContext);
            Assert.False(cover.IsCompleted);
            Assert.Same(top, flow.Stack.Top);
            Assert.False(flow.Selector.Completion.IsCompleted);
            Assert.True(flow.Payments.ManualEntry.IsSaving);
            Assert.Null(current.PreMarkNotice);
            Assert.False(current.CanSubmit);
            Assert.False(Assert.Single(Assert.Single(current.Groups).Products).IsSelected);
            Assert.Equal(40m, current.ShortBy);
            Assert.Equal(reads, flow.Bed.Server.SalesRequestCount);
            Assert.Empty(flow.Bed.Server.CommandCalls);
            Assert.Null(flow.Shell.SalesPushWarning);

            Assert.True(page ? flow.Shell.Pages!.Back() : flow.Stack.CloseTop());
            Assert.Same(flow.Selector, flow.Stack.Top);
            Assert.Same(current, flow.Selection.DataContext);
            Click(Assert.IsType<Button>(flow.Selection.FindName("SelectAllButton")));
            Assert.Equal(60m, current.ShippingFee);
            Assert.Equal(-40m, current.Difference);
            Click(flow.Attach);
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Equal(flow.Order, Assert.Single(Assert.Single(flow.Bed.Server.CommandCalls).Command.Expected!)!.OrderId);
            Assert.Null(flow.Shell.SalesPushWarning);
        }, proof: true, recipientPays: true);

    [Fact]
    public Task Yenilenen_acik_seciciden_vazgecince_kabuk_uyarilmaz() =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            server.MutateOrder(flow.Order, row => row with { Price = 145m });
            Click(flow.Attach);
            Assert.True(WpfWait.Until(() => flow.Selection.DataContext is ShipmentOrderSelectionViewModel { IsStale: true }));
            Assert.Same(flow.Selector, flow.Stack.Top);
            Click(Assert.IsType<Button>(flow.Selection.FindName("CancelButton")));
            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            Assert.Same(flow.Owner, flow.Stack.Top);
            Assert.Null(vm.ErrorMessage);
            Assert.Null(vm.ShipmentWarning);
            Assert.Single(server.CommandCalls);
            Assert.Null(server.Order(flow.Order)!.Row.ShipmentId);
            Assert.True(flow.Stack.CloseTop());
            Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
            Assert.Null(flow.Shell.SalesPushWarning);
        }, "Kargo Beklesin");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Ikinci_esik_karari_beklerken_form_kapanirsa_seride_yalniz_kesin_sonuc_ulasir(bool alreadyShipped) =>
        WithSelection(flow =>
        {
            var vm = flow.Payments.ManualEntry;
            var server = flow.Bed.Server;
            Click(flow.Attach);
            Assert.True(WpfWait.Until(() => flow.Stack.Top?.Content is ShipmentThresholdDrawer));
            var first = Assert.IsType<ShipmentThresholdDrawer>(flow.Stack.Top!.Content);
            var id = Assert.IsType<Guid>(server.Order(flow.Order)!.Row.ShipmentId);
            server.MutateShipment(id, row => row with { Status = "held", HeldAt = SalesEditTestBed.T0.AddHours(2) });
            Click(FindButton(first, "Evet, Kargolansın"));
            Assert.True(WpfWait.Until(() => flow.Stack.Top?.Content is ShipmentThresholdDrawer next && next != first));
            var second = Assert.IsType<ShipmentThresholdDrawer>(flow.Stack.Top!.Content);
            Assert.Equal(SalesCommandMessages.Stale,
                Assert.IsType<ShipmentThresholdDialogViewModel>(second.DataContext).Notice);
            if (alreadyShipped)
                server.MutateShipment(id, row => row with { Status = "shipped", ShippedAt = SalesEditTestBed.T0.AddHours(3) });

            var reply = server.Hold(FakeSalesServer.SalesCommands);
            try
            {
                Click(FindButton(second, "Evet, Kargolansın"));
                Assert.True(WpfWait.Until(() => reply.Arrived.IsCompleted));
                Assert.Equal("shipped", server.Shipment(id)!.Row.Status);
                Assert.Same(flow.Owner, flow.Stack.Top);
                Assert.True(flow.Stack.CloseTop());
                Assert.True(WpfWait.Until(() => flow.Opening.IsCompletedSuccessfully));
                Assert.True(vm.IsSaving);
                Assert.Null(flow.Shell.SalesPushWarning);
                Assert.Null(vm.ShipmentWarning);
            }
            finally { reply.Release(); }

            Assert.True(WpfWait.Until(() => !vm.IsSaving));
            ThemeTestHost.Pump();
            var expected = alreadyShipped
                ? "Siparişler bağlandı. " + SalesCommandMessages.ShipmentDecisionFailed(SalesCommandMessages.ShipmentShippedDecision)
                : null;
            Assert.Equal(expected, vm.ShipmentWarning);
            Assert.Equal(expected, flow.Shell.SalesPushWarning);
            Assert.Null(vm.ErrorMessage);
            Assert.Equal(new[] { SalesCommandKinds.AttachShipment, SalesCommandKinds.ShipmentDecision,
                SalesCommandKinds.ShipmentDecision }, server.CommandCalls.Select(call => call.Command.Kind));
        }, threshold: 100m);

    private static string UnconfirmedWarning =>
        SalesCommandMessages.DekontShipmentFailed(SalesCommandMessages.ManualShipmentUnconfirmed);

    private sealed record PendingAttachment(DrawerStack Stack, DrawerHost Host, MainShellViewModel Shell,
        Task Opening, Drawer Owner, Drawer Selector, GelenOdemelerDrawer View, DekontEkleDrawer Form, Action<bool> Complete,
        Action LoseAttachReply)
    {
        public GelenOdemelerViewModel Payments => (GelenOdemelerViewModel)View.DataContext;
    }

    private sealed record HeartbeatLicense(string CurrentLicenseKey) : ICurrentLicenseProvider;

    private sealed record SelectionFlow(SalesEditTestBed Bed, Guid Customer, Guid Order, DrawerStack Stack,
        DrawerHost Host, MainShellViewModel Shell, Task Opening, Drawer Owner, Drawer Selector, GelenOdemelerDrawer View,
        DekontEkleDrawer Form, SelectedManualShipmentTests.BankState State, Guid Session,
        DekontShipmentCommandTests.ModeReads ModeReads, SalesSyncStateService? Heartbeat)
    {
        public void Tour(bool fail)
        {
            if (fail) Bed.Server.EnqueueStatus(FakeSalesServer.State, 503);
            var tour = Heartbeat!.TourOnceAsync(CancellationToken.None);
            Assert.True(WpfWait.Until(() => tour.IsCompletedSuccessfully));
            Assert.Equal(fail ? SalesStateTourOutcome.Failed : SalesStateTourOutcome.Ok, tour.Result);
        }

        public GelenOdemelerViewModel Payments => (GelenOdemelerViewModel)View.DataContext;
        public ShipmentOrderSelectionDrawer Selection => Assert.IsType<ShipmentOrderSelectionDrawer>(Selector.Content);
        public Button Attach => Assert.Single(VisualChildren<Button>(Selection), b => Equals(b.Content, "Seçilenleri bağla"));

        public void ForceCloseSelector()
        {
            Assert.Same(Selector, Stack.Top);
            Assert.False(Selector.CanClose);
            Selector.Finish(false);
            Assert.True(Selector.Completion.IsCompletedSuccessfully);
            Assert.False(Selector.Completion.Result);
            Assert.Same(Owner, Stack.Top);
        }
    }

    private static async Task WithSelection(Action<SelectionFlow> check, string? directive = null,
        bool showTransfers = true, bool withParent = false, bool proof = false, decimal threshold = 1000m,
        Action<SalesEditTestBed, Guid>? seed = null, bool recipientPays = false, decimal price = 150m,
        bool heartbeat = false, Func<SalesEditTestBed, ShipmentRepository>? shipmentRepo = null)
    {
        using var bed = new SalesEditTestBed();
        bed.LicenseShipping(threshold, fee: 60m);
        var username = $"test_{Guid.NewGuid():N}"[..20];
        var customer = bed.RemoteCustomer(username);
        var session = bed.RemoteSession();
        var order = bed.RemoteOrder(session, customer, price: price, username: username);
        seed?.Invoke(bed, session);
        await bed.PullAsync();
        bed.ModeOn();
        if (recipientPays) bed.Customers.SetRecipientPaysActive(SalesEditTestBed.N(customer), true);
        var state = new SelectedManualShipmentTests.BankState
        {
            CurrentBankState = SelectedManualShipmentTests.Observe(bed) with
            {
                Bank = showTransfers ? TestBankStateSource.Observation().Bank : null,
                SupportsManualShipmentCandidateProof = proof,
            },
        };
        var modeReads = new DekontShipmentCommandTests.ModeReads(bed.Db);
        IBankStateSource source = state;
        SalesSyncStateService? service = null;
        if (heartbeat)
        {
            var observation = state.CurrentBankState!;
            bed.Server.Bank = observation.Bank;
            bed.Server.SupportsShipmentSubset = true;
            bed.Server.Shipping = new(1, threshold, 60m);
            service = new SalesSyncStateService(bed.Api, bed.Envelope, new ReplicaIdentityRepository(bed.Db),
                new SalesSyncStateRepository(bed.Db), new HeartbeatLicense(bed.Server.Lisans), () => bed.Settings,
                NullLogger<SalesSyncStateService>.Instance, () => (observation.AccountId, observation.AuthGeneration));
            Assert.Equal(SalesStateTourOutcome.Ok, await service.TourOnceAsync(CancellationToken.None));
            source = new SalesSyncBankStateSource(service);
        }
        var router = SelectedManualShipmentTests.CreateRouter(bed, source, modeReads, shipmentRepo: shipmentRepo?.Invoke(bed));
        if (proof)
            bed.Server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200, JsonSerializer.Serialize(new
            {
                canSuggestSelection = directive is null,
                orders = new[] { new { orderId = order, version = bed.Server.Order(order)!.Version,
                    sessionId = session, paidRequest = false } },
            }));
        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var stack = new DrawerStack();
            if (withParent) stack.ShowAsync("Alt çekmece", _ => new Grid());
            var vm = new DekontEkleViewModel(bed.Customers, bed.Sessions,
                new PaymentMatcherService(bed.LabelRepo, bed.Shipping), bed.Shipments, bed.Shipping,
                NullLogger<DekontEkleViewModel>.Instance, drawers: stack, editor: router)
            {
                CustomerPlatform = "tiktok", CustomerUsername = username,
                AmountText = recipientPays ? "170" : (directive is null && threshold > price ? price + 60m : price)
                    .ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            using var harness = MainShellTestHarness.Build(drawers: stack, pages: new PageStack(), bankStateSource: source,
                licensed: !heartbeat, gelenOdemelerFactory: _ => new GelenOdemelerViewModel(vm));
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
                if (directive is not null)
                    Click(FindButton(Assert.IsType<ShipmentDirectiveDrawer>(stack.Top!.Content), directive));
                Assert.True(WpfWait.Until(() => stack.Top?.Content is ShipmentOrderSelectionDrawer));
                var selection = Assert.IsType<ShipmentOrderSelectionDrawer>(stack.Top!.Content);
                window.UpdateLayout();
                if (proof && directive is null)
                    Assert.True(Assert.IsType<ShipmentOrderSelectionViewModel>(selection.DataContext).AreAllSelected);
                else Click(Assert.IsType<Button>(selection.FindName("SelectAllButton")));
                check(new SelectionFlow(bed, customer, order, stack, host, harness.Vm, opening, owner, stack.Top!, view, form,
                    state, session, modeReads, service));
            }
            finally { window.Close(); }
        });
        Assert.True(error is null, error);
    }

    private static Task WhileAttaching(bool showTransfers, Action<PendingAttachment> check, bool withParent = false) =>
        WithSelection(flow =>
        {
            var bed = flow.Bed;
            var order = flow.Order;
            var customer = flow.Customer;
            var vm = flow.Payments.ManualEntry;
            var stack = flow.Stack;
            var selection = flow.Selection;
            var owner = flow.Owner;
            var reply = bed.Server.Hold(FakeSalesServer.SalesCommands);
            try
            {
                Click(flow.Attach);
                Assert.True(WpfWait.Until(() => reply.Arrived.IsCompleted || !vm.IsSaving));
                Assert.True(reply.Arrived.IsCompletedSuccessfully);
                ThemeTestHost.Pump();
                Assert.True(vm.IsSaving);
                var selector = flow.Selector;
                Assert.Same(selector, stack.Top);
                Assert.Same(selection, selector.Content);
                Assert.Same(owner, stack.Items[^2]);
                Assert.False(owner.CanClose);
                Assert.False(selector.CanClose);
                Assert.False(Assert.IsType<Button>(selection.FindName("CancelButton")).IsEnabled);
                Assert.Contains(VisualChildren<TextBlock>(selection), text => text.IsVisible && text.Text == "Kaydediliyor…");
                var shipment = Assert.IsType<Guid>(bed.Server.Order(order)!.Row.ShipmentId);
                Assert.Null(bed.LabelRepo.GetById(SalesEditTestBed.N(order))!.ShipmentId);
                Assert.False(bed.Customers.GetById(SalesEditTestBed.N(customer))!.RecipientPaysActive);

                check(new PendingAttachment(stack, flow.Host, flow.Shell, flow.Opening, owner, selector, flow.View, flow.Form,
                    Complete, LoseAttachReply));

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
                            if (selector.IsTop)
                            {
                                Assert.True(stack.CloseTop());
                                Assert.False(selector.Completion.IsCompleted);
                            }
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
                        ? "Siparişler bağlandı. Kargo kararının sonucunu kargo dosyasından kontrol edin."
                        : null;
                    Assert.Equal(expected, flow.Shell.SalesPushWarning);
                }
            }
            finally { reply.Release(); }
        }, "Alıcı Ödemeli", showTransfers, withParent);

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
    // Kişi kapsamı (spec 2026-12-21 §6): bağlı hesabın siparişi adaylardadır, ön işareti kapatmaz; tutar ikisini kapsar.
    [InlineData("290", true, true, null)]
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
        Guid? siblingOrder = null;
        if (withSiblingOrder)
        {
            sibling = Guid.NewGuid();
            var siblingUsername = $"test_{Guid.NewGuid():N}"[..20];
            bed.Server.SeedCustomer(sibling.Value, "instagram", siblingUsername, displayName: null);
            // Aynı yayın: tek fark bağlı hesaptaki sipariş.
            siblingOrder = bed.RemoteOrder(session, sibling.Value, price: 80m, username: siblingUsername);
            bed.Server.MutateOrder(siblingOrder.Value, row => row with { Platform = "instagram" });
        }
        await bed.PullAsync();
        bed.ModeOn();
        if (sibling is { } siblingId)
        {
            var linkedId = SalesEditTestBed.N(siblingId);
            var groupId = Guid.NewGuid().ToString("N");
            bed.Customers.SetGroupId(SalesEditTestBed.N(customer), groupId);
            bed.Customers.SetGroupId(linkedId, groupId);
            Assert.Equal("instagram", Assert.Single(bed.LabelRepo.GetUnattachedByPerson(bed.Customers.GetPerson(linkedId), OrderDeck.Core.Customers.PersonSet.Action), label => label.CustomerId == linkedId).Platform);
            Assert.Contains(linkedId, bed.Customers.GetPaymentPerson(SalesEditTestBed.N(customer)).MemberIds);
        }
        var expectedOrders = siblingOrder is { } linkedOrder ? new[] { order, linkedOrder } : [order];
        bed.Server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200, JsonSerializer.Serialize(new
        {
            canSuggestSelection = true,
            orders = expectedOrders.Select(id => new { orderId = id, version = bed.Server.Order(id)!.Version,
                sessionId = session, paidRequest = false }),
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
                drawers: drawers, editor: router)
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
            Assert.Equal(expectedOrders.Order(), stream.Products.Select(product => product.Order.Id).Order());
            Assert.All(stream.Products, product => Assert.Equal(expectedMarked, product.IsSelected));
            Assert.Equal(expectedMarked, selectionVm.CanSubmit);
            Assert.Equal((decimal?)expectedShortBy, selectionVm.ShortBy);

            selector.Measure(new Size(400, 500));
            selector.Arrange(new Rect(0, 0, 400, 500));
            ThemeTestHost.Pump();
            selector.UpdateLayout();
            var checks = VisualChildren<CheckBox>(selector).ToList();
            Assert.Equal(stream.Products.Count, checks.Count);
            Assert.All(checks, check =>
            {
                Assert.Contains(check.DataContext, stream.Products);
                Assert.Equal<bool?>(expectedMarked, check.IsChecked);
            });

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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task Bayat_secim_tek_kaydette_bos_ve_guncel_liste_acar(bool confirm, bool shortage) =>
        CheckStaleSelectionAsync(confirm, endpointMissing: false, shortage);

    [Fact]
    public Task Bayat_secimden_sonraki_komut_ucu_hatasi_kendi_uyarisini_gosterir() =>
        CheckStaleSelectionAsync(confirm: true, endpointMissing: true);

    [Fact]
    public Task Bayat_secimde_guncel_alici_odemeli_isaretiyle_ucret_ve_fark_yeniden_hesaplanir() =>
        CheckStaleSelectionAsync(confirm: true, endpointMissing: false, recipientPaysChanged: true);

    private static async Task CheckStaleSelectionAsync(bool confirm, bool endpointMissing, bool shortage = false,
        bool recipientPaysChanged = false)
    {
        using var bed = new SalesEditTestBed();
        bed.LicenseShipping(threshold: 1000m, fee: shortage || recipientPaysChanged ? 60m : 0m);
        var (session, customer, order) = await bed.RemoteLabelAsync(150m);
        bed.ModeOn();
        var state = new SelectedManualShipmentTests.BankState
        {
            CurrentBankState = SelectedManualShipmentTests.Observe(bed) with
                { SupportsManualShipmentCandidateProof = true },
        };
        var router = SelectedManualShipmentTests.CreateRouter(bed, state);
        void QueueProof() => bed.Server.EnqueueJson(FakeSalesServer.ManualShipmentCandidates, 200,
            JsonSerializer.Serialize(new
            {
                canSuggestSelection = true,
                orders = new[] { new { orderId = order, version = bed.Server.Order(order)!.Version,
                    sessionId = session, paidRequest = false } },
            }));
        QueueProof();

        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var drawers = new RecordingDrawers();
            var vm = new DekontEkleViewModel(bed.Customers, bed.Sessions,
                new PaymentMatcherService(bed.LabelRepo, bed.Shipping), bed.Shipments, bed.Shipping,
                NullLogger<DekontEkleViewModel>.Instance, drawers: drawers, editor: router)
            {
                AmountText = recipientPaysChanged ? "210" : "150", CustomerPlatform = "tiktok",
                CustomerUsername = bed.Customers.GetById(SalesEditTestBed.N(customer))!.Username,
            };
            var closed = drawers.ShowAsync("Elle gir", drawer => new DekontEkleDrawer(drawer, vm));
            var form = Assert.IsType<DekontEkleDrawer>(drawers.Stack.Top!.Content);
            var window = WpfWait.OffScreenWindow(new DrawerHost { DataContext = drawers.Stack }, 400, 740);
            try
            {
                Click(FindButton(form, "Kaydet"));
                if (shortage)
                {
                    var directive = Assert.IsType<ShipmentDirectiveDrawer>(drawers.Stack.Top!.Content);
                    Click(FindButton(directive, "Kargo Beklesin"));
                }
                Assert.True(WpfWait.Until(() => drawers.Stack.Top?.Content is ShipmentOrderSelectionDrawer || !vm.IsSaving));
                var drawer = drawers.Stack.Top!;
                var selector = Assert.IsType<ShipmentOrderSelectionDrawer>(drawer.Content);
                Button Attach() => Assert.Single(VisualChildren<Button>(selector),
                    button => Equals(button.Content, "Seçilenleri bağla"));
                ThemeTestHost.Pump();
                window.UpdateLayout();
                Assert.Equal<bool?>(!shortage, Assert.Single(VisualChildren<CheckBox>(selector)).IsChecked);
                if (shortage) Click(Assert.IsType<Button>(selector.FindName("SelectAllButton")));
                if (recipientPaysChanged)
                {
                    var initial = Assert.IsType<ShipmentOrderSelectionViewModel>(selector.DataContext);
                    Assert.Equal(60m, initial.ShippingFee);
                    Assert.Equal(0m, initial.Difference);
                    // İlk komut yola çıktıktan sonra değişsin: sunucunun 409 yanıtıyla yenilenen listeyi sınıyoruz.
                    bed.Server.DuringPush = endpoint =>
                    {
                        if (endpoint == FakeSalesServer.SalesCommands && bed.Server.CommandCalls.Count == 1)
                            bed.Customers.SetRecipientPaysActive(SalesEditTestBed.N(customer), true);
                    };
                }
                var reads = bed.Server.SalesRequestCount;
                bed.Server.MutateOrder(order, previous => previous with { Price = 145m });
                QueueProof();
                var first = Attach();
                Click(first);
                first.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, first));

                Assert.True(WpfWait.Until(() => selector.DataContext is ShipmentOrderSelectionViewModel { IsStale: true }
                    || !vm.IsSaving));
                Assert.True(vm.IsSaving);
                Assert.Same(drawer, drawers.Stack.Top);
                Assert.False(drawer.Completion.IsCompleted);
                Assert.True(drawer.CanClose);
                var refreshed = Assert.IsType<ShipmentOrderSelectionViewModel>(selector.DataContext);
                var row = Assert.Single(Assert.Single(refreshed.Groups).Products);
                Assert.Equal(order, row.Order.Id);
                Assert.Equal(145m, row.Order.Price);
                Assert.Equal(2, row.Order.Version);
                Assert.False(row.IsSelected);
                Assert.Null(refreshed.PreMarkNotice);
                Assert.Null(refreshed.Result);
                Assert.False(refreshed.CanSubmit);
                ThemeTestHost.Pump();
                window.UpdateLayout();
                Assert.Equal<bool?>(false, Assert.Single(VisualChildren<CheckBox>(selector)).IsChecked);
                Assert.False(Attach().IsEnabled);
                var close = Assert.IsType<Button>(selector.FindName("CloseWithoutAttachButton"));
                Assert.True(close.IsEnabled);
                Assert.Contains(VisualChildren<TextBlock>(selector),
                    text => text.IsVisible && text.Text == "Bilgi değişti, yenilendi");
                Assert.Equal(reads + 2, bed.Server.SalesRequestCount); // Bağlama ve yeni aday kanıtı.
                var original = Assert.Single(bed.Server.CommandCalls);
                Assert.Equal(1, Assert.Single(original.Command.Expected!)!.Version);
                Assert.Null(bed.Server.Order(order)!.Row.ShipmentId);
                Assert.Null(vm.ErrorMessage);

                if (confirm)
                {
                    if (endpointMissing) bed.Server.EnqueueStatus(FakeSalesServer.Commands, 404);
                    Click(Assert.IsType<Button>(selector.FindName("SelectAllButton")));
                    Assert.False(close.IsEnabled);
                    if (recipientPaysChanged)
                    {
                        Assert.Equal(0m, refreshed.ShippingFee);
                        Assert.Equal(65m, refreshed.Difference);
                    }
                    Click(Attach());
                }
                else Assert.True(drawers.CloseTop());

                Assert.True(WpfWait.Until(() => !vm.IsSaving));
                ThemeTestHost.Pump();
                var opened = shortage
                    ? new[] { typeof(DekontEkleDrawer), typeof(ShipmentDirectiveDrawer), typeof(ShipmentOrderSelectionDrawer) }
                    : new[] { typeof(DekontEkleDrawer), typeof(ShipmentOrderSelectionDrawer) };
                Assert.Equal(opened, drawers.Opened);
                var commands = new List<string> { SalesCommandKinds.AttachShipment };
                if (confirm) commands.Add(SalesCommandKinds.AttachShipment);
                if (shortage && confirm && !endpointMissing) commands.Add(SalesCommandKinds.ShipmentDecision);
                Assert.Equal(commands, bed.Server.CommandCalls.Select(call => call.Command.Kind));
                if (confirm)
                {
                    var second = bed.Server.CommandCalls[1];
                    Assert.NotEqual(original.Command.CommandId, second.Command.CommandId);
                    var selected = Assert.Single(second.Command.Expected!)!;
                    Assert.Equal(order, selected.OrderId);
                    Assert.Equal(2, selected.Version);
                }
                Assert.Equal(endpointMissing
                    ? SalesCommandMessages.DekontShipmentFailed(SalesCommandMessages.EndpointMissing) : null, vm.ErrorMessage);
                Assert.Null(vm.ShipmentWarning);
                var applied = confirm && !endpointMissing;
                Assert.Equal(applied, closed.IsCompletedSuccessfully);
                if (applied) Assert.True(closed.Result);
                else Assert.Same(form, Assert.Single(drawers.Stack.Items).Content);
                var shipment = bed.Server.Order(order)!.Row.ShipmentId;
                Assert.Equal(applied, shipment.HasValue);
                if (applied) Assert.Equal(shortage ? "held" : "pending", bed.Server.Shipment(shipment!.Value)!.Row.Status);
                Assert.Equal(applied, bed.LabelRepo.GetById(SalesEditTestBed.N(order))!.ShipmentId is not null);
                Assert.Equal(applied ? 1 : 0, bed.Scalar<int>("SELECT COUNT(*) FROM Shipment"));
                Assert.Equal(0, bed.Scalar<int>("SELECT COUNT(*) FROM Payment"));
                Assert.Empty(bed.Server.Faults);
            }
            finally { window.Close(); }
        });
        Assert.True(error is null, error);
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
