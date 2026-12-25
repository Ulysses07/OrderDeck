using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OrderDeck.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace OrderDeck.App.Views;

public partial class MainShellView : UserControl
{
    public MainShellView()
    {
        InitializeComponent();
        // App.Host yalnız uygulama açılışında kurulur; kompozisyon testi bu
        // kontrolü DI olmadan örnekliyor (amaç XAML'ın çözülebildiğini
        // kanıtlamak). Üretimde App.Host her zaman dolu — davranış değişmez.
        if (App.Host is not null)
            DataContext = App.Host.Services.GetRequiredService<MainShellViewModel>();
        Loaded += OnLoaded;
        // Window-bubbled ESC handler — cancels backup-selection mode without
        // requiring focus on a particular control. We attach in Loaded so the
        // ancestor window is materialised.
        Loaded += AttachWindowEscHandler;
    }

    private void AttachWindowEscHandler(object sender, RoutedEventArgs e)
    {
        var win = Window.GetWindow(this);
        if (win is null) return;
        // Use PreviewKeyDown so we get the key before TextBoxes consume it for
        // their own purposes (typing ESC into a text input still cancels mode,
        // matching most apps' behaviour).
        win.PreviewKeyDown -= OnWindowPreviewKeyDown;
        win.PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Gate açıkken bu handler'ın gördüğü kısayollar (ESC, Ctrl+K) susar.
        // ShellHost.IsEnabled=false yalnız odak/tıklamayı keser; handler
        // Window'a bağlı olduğu için ondan etkilenmiyor — ESC arkadaki
        // çekmeceyi kapatırdı.
        //
        // Window.InputBindings'teki KeyBinding'ler (F-tuşları, Ctrl+Shift+E…)
        // BU ERKEN DÖNÜŞTEN etkilenmiyor: aşağıdaki kod yalnız kendi işini
        // atlıyor, KeyBinding eşleşmesi bu handler'dan sonra ayrıca koşuyor.
        // e.Handled=true onları keserdi ama gate'in kendi metin kutularına
        // tuş gitmesini de keserdi — bu yüzden susturma koleksiyonu boşaltarak
        // yapılıyor: WpfStartupEnvironment.SilenceShortcutsWhileGateIsOpen.
        if (App.Host?.Services.GetRequiredService<Services.Gates.AppGateStack>().IsOpen == true)
            return;

        // Ctrl+K → ürün kodu kutusuna odaklan. ESC kontrolünden ÖNCE olmalı:
        // aşağıdaki erken dönüş Escape dışındaki her tuşu eler.
        if (HandleProductShortcut(e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Escape) return;

        // Normal sıra çekmece → sayfa → yedek seçim modu. Gönderim sırasında
        // kilitli çekmecenin önünde sayfa varsa Esc sayfadan geri döner.
        // Sayfa yoksa da kilitli çekmece Esc'i tüketir.
        if (App.Host is not null)
        {
            var drawers = App.Host.Services.GetRequiredService<Services.Drawers.DrawerStack>();
            if (drawers.Top is { CanClose: false })
            {
                App.Host.Services.GetRequiredService<Services.Pages.PageStack>().Back();
                e.Handled = true;
                return;
            }

            if (drawers.CloseTop() || App.Host.Services.GetRequiredService<Services.Pages.PageStack>().Back())
            {
                e.Handled = true;
                return;
            }
        }

        if (DataContext is not MainShellViewModel vm) return;
        if (!vm.IsInBackupSelectionMode) return;

        vm.CancelBackupSelectionCommand.Execute(null);
        e.Handled = true;
    }

    internal bool HandleProductShortcut(Key key, ModifierKeys modifiers)
    {
        if (key != Key.K || (modifiers & ModifierKeys.Control) == 0) return false;
        // Çekmece açıkken kısayolu tüket, arkadaki kodu seçme.
        if (DrawerLayer.DataContext is not Services.Drawers.DrawerStack { IsOpen: true })
            ProductBar.FocusCode();
        return true;
    }

    /// <summary>
    /// Mockup'ın iki kırılımı. WPF'te medya sorgusu yok; pencere boyutunu
    /// ViewModel'e bayrak olarak bildiriyoruz ki stiller DataTrigger ile
    /// tepki versin. Eşikler mockup'taki @media değerleriyle birebir.
    /// </summary>
    private const double CompactWidth = 1360;
    private const double ShortHeight = 850;

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is not MainShellViewModel vm) return;
        vm.IsCompact = e.NewSize.Width < CompactWidth;
        vm.IsShort = e.NewSize.Height < ShortHeight;
    }

    /// <summary>FİYAT değişikliğinin satır içi sonucunun yeri: kuyrukla paylaştığı hücrenin en çok yarısı ve
    /// kuyruğun vazgeçilmez payı (<see cref="Shell.PrintQueuePanel.ReservedHeight"/> — sekme başlığı + bir satır)
    /// hiç verilmez; sığmayan içerik sonucun içinde kaydırılır, "Kapat" başlıkta kalır. Yayında kuyruk sürekli
    /// kullanılıyor, sonuç bir kerelik: büyük ekranda uzun bir liste kuyruğu tek satıra indirmesin. Hücrenin boyu
    /// sonuca bağlı değil (yıldız satır) — döngü yok; kuyruğun boyu değişince de yeniden hesaplanır (sekme
    /// başlığı ilk ölçümde belli olur).</summary>
    private void OnQueueAreaSizeChanged(object sender, SizeChangedEventArgs e)
        => CodePriceResult.Room = Math.Min(
            QueueArea.ActualHeight / 2, QueueArea.ActualHeight - QueuePanel.ReservedHeight);

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Phase 4c: trial just started this session — show banner once.
        // Sohbet vaat edilmez: denemede TikTok/YouTube/Facebook kapalı, Instagram ise Facebook Sayfası
        // bağlantısı ister ve o bağlantının sunucu ucu giriş yapmış (lisanslı) müşteri bekler.
        var licenseService = global::OrderDeck.App.App.Host.Services
            .GetRequiredService<global::OrderDeck.Licensing.Services.LicenseService>();
        if (licenseService.JustStartedTrial)
        {
            System.Windows.MessageBox.Show(
                "Deneme süresi başladı. 14 gün boyunca uygulamayı ücretsiz deneyebilirsiniz. " +
                "Canlı yayın sohbeti (Instagram dahil) lisanslı hesapla giriş yapınca açılır.",
                "OrderDeck — Deneme süresi",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);

            // Flag'i hemen düş — bir sonraki Loaded'da göstermesin
            licenseService.AcknowledgeTrialStartBanner();
        }
    }
}
