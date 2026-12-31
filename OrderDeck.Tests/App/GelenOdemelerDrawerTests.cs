using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sync;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Core.Payments;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Settings;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing.Api.Models;
using OrderDeck.Tests.TestHelpers;

namespace OrderDeck.Tests.App;

/// <summary>
/// "Gelen Ödemeler" formu (<see cref="DekontEkleDrawer"/>; 2026-10-19'a kadar "Yeni Dekont"): operatörün gördüğü
/// metinler. Müşteri zorunlu, ama boşken Kaydet yalnız pasifleşir ve satır içi hata hiç görünmez; bu yüzden zorunluluğu
/// formun kendisi söylemeli. Dekont kaydı kalktığı için formda "dekont" geçmez.
/// </summary>
public class GelenOdemelerDrawerTests
{
    [Fact]
    public void Uzun_havale_listesinde_kaydirip_sonraki_sayfaya_ulasilir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var observed = TestBankStateSource.Observation();
            var rows = Enumerable.Range(1, 50).Select(number => new BankTransferItem(
                Guid.NewGuid(), 1, "awaiting", number, DateTimeOffset.UnixEpoch,
                null, null, false, null, null, null, [], [], null, null, null, null, null, null, null,
                false, null, null, null)).ToArray();
            var viewModel = new BankTransfersViewModel(() => observed, (_, _, _, _) =>
                Task.FromResult(new BankApiResult<BankTransferPage>(new BankTransferPage(rows, Guid.NewGuid().ToString("N")), 200, null)));
            viewModel.ActivateAsync().GetAwaiter().GetResult();
            var view = new BankTransfersView { DataContext = viewModel };
            view.Measure(new Size(400, 500));
            view.Arrange(new Rect(0, 0, 400, 500));
            view.UpdateLayout();
            ThemeTestHost.Pump();

            var scroll = Assert.Single(Descendants(view).OfType<ScrollViewer>());
            var more = Descendants(view).OfType<Button>().Single(b => Equals(b.Content, "Daha fazla"));
            Assert.True(scroll.ScrollableHeight > 0);
            Assert.True(more.TranslatePoint(new Point(), scroll).Y >= scroll.ViewportHeight);
            scroll.ScrollToEnd();
            ThemeTestHost.Pump();
            view.UpdateLayout();
            Assert.True(scroll.VerticalOffset > 0);
            var visibleY = more.TranslatePoint(new Point(), scroll).Y;
            Assert.True(visibleY >= 0 && visibleY + more.ActualHeight <= scroll.ViewportHeight);
        });
        Assert.Null(error);
    }

    [Theory]
    [InlineData(1366, true, false, false, true, "awaiting")]
    [InlineData(960, true, false, false, true, "awaiting")]
    [InlineData(960, false, true, false, true, "approved")]
    [InlineData(1366, false, false, true, true, "approved")]
    [InlineData(960, false, false, false, true, null)]
    [InlineData(1366, true, false, false, false, null)]
    public void Banka_durumu_gorunumu_ve_ilk_okumayi_belirler(int width, bool enabled,
        bool stopped, bool revertable, bool verified, string? expectedState)
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var stack = new DrawerStack();
            var previous = TestBankStateSource.Observation();
            var observed = previous with
            {
                Bank = previous.Bank! with
                {
                    Enabled = enabled, Stopped = stopped, Revertable = revertable,
                    ShippingPending = 0, WpfScopeVerified = verified,
                },
            };
            var source = new TestBankStateSource { CurrentBankState = observed };
            var reads = new List<string>();
            using var harness = MainShellTestHarness.Build(drawers: stack, bankStateSource: source,
                gelenOdemelerFactory: manual => new GelenOdemelerViewModel(manual, () => source.CurrentBankState,
                    (_, state, _, _) =>
                    {
                        reads.Add(state);
                        return Task.FromResult(new BankApiResult<BankTransferPage>(new BankTransferPage([], null), 200, null));
                    }));

            var opening = harness.Vm.OpenDekontEkleCommand.ExecuteAsync(null);
            var content = Assert.IsAssignableFrom<FrameworkElement>(stack.Top!.Content);
            content.Measure(new Size(width, 768));
            content.Arrange(new Rect(0, 0, width, 768));
            content.UpdateLayout();
            ThemeTestHost.Pump();
            var manualTab = Assert.IsType<TabItem>(content.FindName("ManualEntryTab"));
            var transfersTab = Assert.IsType<TabItem>(content.FindName("TransfersTab"));
            if (expectedState is null)
            {
                Assert.True(manualTab.IsSelected);
                Assert.Equal(Visibility.Collapsed, transfersTab.Visibility);
                Assert.Empty(reads);
            }
            else
            {
                Assert.True(transfersTab.IsSelected);
                Assert.Equal(expectedState, Assert.Single(reads));
            }

            Assert.True(stack.CloseTop());
            Assert.True(WpfWait.Until(() => opening.IsCompletedSuccessfully));
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public void Son_onayin_sayaci_erken_dusebilir_geri_alma_sonucu_ayni_kapsamda_kalir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var initial = TestBankStateSource.Observation();
            initial = initial with
            {
                Bank = initial.Bank! with { Enabled = false, Stopped = false, Revertable = true, ShippingPending = 0 },
            };
            var afterRevert = initial with { Bank = initial.Bank! with { Revertable = false } };
            var payments = new GelenOdemelerViewModel(BuildViewModel());
            payments.Open(initial);
            Assert.True(payments.IsHavalelerActive);

            payments.UpdateBankState(afterRevert, finishingBankRevert: true);
            Assert.True(payments.HasBankTransfers);
            Assert.True(payments.IsHavalelerActive);

            payments.UpdateBankState(afterRevert);
            Assert.False(payments.HasBankTransfers);
            Assert.False(payments.IsHavalelerActive);

            payments.Open(initial);
            payments.UpdateBankState(afterRevert with { AccountId = Guid.NewGuid() }, finishingBankRevert: true);
            Assert.Null(payments.BankState);
            Assert.False(payments.HasBankTransfers);
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public void Havaleler_yalniz_acik_ve_etkin_cekmecede_istek_acar()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var stack = new DrawerStack();
            var observed = TestBankStateSource.Observation();
            var source = new TestBankStateSource { CurrentBankState = observed };
            var pending = new TaskCompletionSource<BankApiResult<BankTransferPage>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = new List<CancellationToken>();
            using var harness = MainShellTestHarness.Build(drawers: stack, bankStateSource: source,
                gelenOdemelerFactory: manual => new GelenOdemelerViewModel(manual, () => source.CurrentBankState,
                    (_, state, cursor, ct) =>
                    {
                        Assert.NotNull(stack.Top);
                        Assert.Equal("awaiting", state);
                        Assert.Null(cursor);
                        reads.Add(ct);
                        return pending.Task;
                    }));

            source.Publish(observed);
            Assert.Empty(reads);
            var open = harness.Vm.OpenDekontEkleCommand.ExecuteAsync(null);
            var content = Assert.IsAssignableFrom<FrameworkElement>(stack.Top!.Content);
            Arrange(content);
            var manual = Assert.IsType<TabItem>(content.FindName("ManualEntryTab"));
            var bank = Assert.IsType<TabItem>(content.FindName("TransfersTab"));
            var presenter = Assert.IsAssignableFrom<ContentControl>(content.FindName("BankTransfersContent"));
            Assert.IsType<BankTransfersView>(presenter.Content);
            Assert.Single(reads);

            manual.IsSelected = true;
            Assert.True(reads[0].IsCancellationRequested);
            source.Publish(observed);
            Assert.Single(reads);
            bank.IsSelected = true;
            Assert.Equal(2, reads.Count);

            Assert.True(stack.CloseTop());
            Assert.True(reads[1].IsCancellationRequested);
            pending.SetResult(new BankApiResult<BankTransferPage>(new BankTransferPage([], null), 200, null));
            Assert.True(WpfWait.Until(() => open.IsCompletedSuccessfully));
            source.Publish(observed);
            Assert.Equal(2, reads.Count);
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public void Acilista_havaleler_secilir_elle_gir_alanlari_sekme_degisiminde_kalir_yeni_acilista_bostur()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var stack = new DrawerStack();
            var source = new TestBankStateSource { CurrentBankState = TestBankStateSource.Observation() };
            using var harness = MainShellTestHarness.Build(drawers: stack, bankStateSource: source);
            var command = harness.Vm.OpenDekontEkleCommand;
            var open = command.ExecuteAsync(null);
            var top = stack.Top!;
            Assert.Equal("Gelen Ödemeler", top.Title);
            var content = Assert.IsAssignableFrom<FrameworkElement>(top.Content);
            Arrange(content);
            var transfers = Assert.IsType<TabItem>(content.FindName("TransfersTab"));
            var manual = Assert.IsType<TabItem>(content.FindName("ManualEntryTab"));
            Assert.True(transfers.IsSelected);
            var bankContent = Assert.IsAssignableFrom<ContentControl>(content.FindName("BankTransfersContent"));
            var payments = Assert.IsType<GelenOdemelerViewModel>(bankContent.DataContext);
            Assert.Same(source.CurrentBankState, payments.BankState);
            Assert.True(payments.IsHavalelerActive);

            manual.IsSelected = true;
            Assert.False(payments.IsHavalelerActive);
            var form = Assert.IsType<DekontEkleDrawer>(manual.Content);
            var username = FindTextBox(form, "CustomerUsername");
            var amount = FindTextBox(form, "AmountText");
            username.SetCurrentValue(TextBox.TextProperty, "kullanici");
            amount.SetCurrentValue(TextBox.TextProperty, "250,50");
            var vm = Assert.IsType<DekontEkleViewModel>(form.DataContext);
            vm.CustomerPlatform = "instagram";
            transfers.IsSelected = true;
            manual.IsSelected = true;
            Assert.Same(form, manual.Content);
            Assert.Equal("kullanici", username.Text);
            Assert.Equal("250,50", amount.Text);
            Assert.Equal("kullanici", vm.CustomerUsername);
            Assert.Equal("250,50", vm.AmountText);
            Assert.Equal("instagram", vm.CustomerPlatform);

            Assert.True(stack.CloseTop());
            Assert.Null(payments.BankState);
            Assert.False(payments.IsHavalelerActive);
            Assert.True(WpfWait.Until(() => open.IsCompleted));
            Assert.True(open.IsCompletedSuccessfully);
            Assert.True(command.CanExecute(null));
            var reopened = command.ExecuteAsync(null);
            var second = Assert.IsAssignableFrom<FrameworkElement>(stack.Top!.Content);
            var secondManual = Assert.IsType<TabItem>(second.FindName("ManualEntryTab"));
            var secondForm = Assert.IsType<DekontEkleDrawer>(secondManual.Content);
            Assert.NotSame(form, secondForm);
            var secondVm = Assert.IsType<DekontEkleViewModel>(secondForm.DataContext);
            Assert.Empty(secondVm.CustomerUsername);
            Assert.Empty(secondVm.AmountText);
            Assert.Empty(secondVm.CustomerPlatform);
            stack.CloseTop();
            Assert.True(WpfWait.Until(() => reopened.IsCompletedSuccessfully));
        });

        Assert.True(error is null, error);
    }

    [Fact]
    public void Sonradan_gelen_banka_elle_giri_degistirmez_ve_yeni_hesap_acik_cekmecede_banka_gostermez()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var stack = new DrawerStack();
            var current = TestBankStateSource.Observation();
            var source = new TestBankStateSource
            {
                CurrentBankState = current with { Bank = current.Bank! with { WpfScopeVerified = false } },
            };
            using var harness = MainShellTestHarness.Build(drawers: stack, bankStateSource: source);
            var opening = harness.Vm.OpenDekontEkleCommand.ExecuteAsync(null);
            var content = Assert.IsAssignableFrom<FrameworkElement>(stack.Top!.Content);
            Arrange(content);
            var transfers = Assert.IsType<TabItem>(content.FindName("TransfersTab"));
            var manual = Assert.IsType<TabItem>(content.FindName("ManualEntryTab"));
            Assert.Equal(Visibility.Collapsed, transfers.Visibility);
            Assert.True(manual.IsSelected);

            var form = Assert.IsType<DekontEkleDrawer>(manual.Content);
            FindTextBox(form, "AmountText").SetCurrentValue(TextBox.TextProperty, "100");
            source.Publish(current);
            ThemeTestHost.Pump();
            Assert.Equal(Visibility.Visible, transfers.Visibility);
            Assert.True(manual.IsSelected);
            transfers.IsSelected = true;

            source.Publish(current with { AccountId = Guid.NewGuid() });
            ThemeTestHost.Pump();
            Assert.Equal(Visibility.Collapsed, transfers.Visibility);
            Assert.True(manual.IsSelected);
            Assert.Equal("100", FindTextBox(form, "AmountText").Text);

            source.Publish(current);
            ThemeTestHost.Pump();
            Assert.Equal(Visibility.Collapsed, transfers.Visibility);
            stack.CloseTop();
            Assert.True(WpfWait.Until(() => opening.IsCompletedSuccessfully));
        });

        Assert.True(error is null, error);
    }

    [Fact]
    public void Form_musterinin_zorunlu_oldugunu_soyler_dekont_demez()
    {
        var texts = new List<string>();
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var stack = new DrawerStack();
            stack.ShowAsync(DekontEkleViewModel.DrawerTitle, d => new DekontEkleDrawer(d, BuildViewModel()));
            var drawer = Assert.IsType<DekontEkleDrawer>(stack.Top!.Content);
            texts.AddRange(Descendants(drawer).OfType<TextBlock>().Select(t => t.Text ?? ""));
        });

        Assert.Null(error);
        Assert.Contains("MÜŞTERİ (ZORUNLU)", texts);
        Assert.DoesNotContain(texts, t => t.Contains("dekont", StringComparison.OrdinalIgnoreCase));
    }

    private static TextBox FindTextBox(DekontEkleDrawer drawer, string path) =>
        Descendants(drawer).OfType<TextBox>().Single(box => box.GetBindingExpression(TextBox.TextProperty)
            ?.ParentBinding.Path.Path == path);

    private static void Arrange(FrameworkElement content)
    {
        content.Measure(new Size(400, 700));
        content.Arrange(new Rect(0, 0, 400, 700));
        content.UpdateLayout();
        ThemeTestHost.Pump();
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

    /// <summary>Bağımlılıklar gerçek ama bellekte; çekmece açılırken hiçbiri kullanılmıyor.</summary>
    private static DekontEkleViewModel BuildViewModel()
    {
        var db = new InMemorySqlite();
        new MigrationRunner(db).Run();
        var labels = new LabelRepository(db);
        var shipping = new ShippingSettingsProvider(new SalesSyncStateRepository(db), new AppSettings());
        return new DekontEkleViewModel(
            new CustomerRepository(db),
            new SessionRepository(db),
            new PaymentMatcherService(labels, shipping),
            new ShipmentService(new ShipmentRepository(db), labels, new CustomerRepository(db), shipping, () => 1_000L),
            shipping,
            NullLogger<DekontEkleViewModel>.Instance);
    }
}

internal sealed class TestBankStateSource : IBankStateSource
{
    public BankStateObservation? CurrentBankState { get; set; }
    public event EventHandler? BankStateChanged;

    public void Publish(BankStateObservation? observation)
    {
        CurrentBankState = observation;
        BankStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public static BankStateObservation Observation() => new(
        Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(),
        new BankCountDto(true, false, false, 2, 9, null, 0, 1, false, WpfScopeVerified: true),
        false, DateTimeOffset.UtcNow);
}
