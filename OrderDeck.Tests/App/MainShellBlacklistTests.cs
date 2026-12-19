using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.ViewModels;
using OrderDeck.App.Views.Drawers;
using OrderDeck.Core.Chat;

namespace OrderDeck.Tests.App;

/// <summary>
/// Sohbetten / kuyruktan kara listeye alma (ortak sözleşme 2026-12-19): YouTube'da kimlik kanal kimliğidir.
/// Çekmecenin kutusu satırdaki adı gösterir, kara listeye kimlik yazılır, ve müşteri bu akışta ilk kez açılıyorsa
/// görünen adıyla açılır: kara liste sayfasında kanal kimliği değil handle görünür.
/// </summary>
public class MainShellBlacklistTests
{
    /// <summary>İçeriği gerçek çekmece yığınıyla kurar ve operatörün "Kara Listeye Al"a basmasını taklit eder.</summary>
    private sealed class ConfirmingDrawers : IDrawerService
    {
        public string? ShownUsernameBoxText { get; private set; }

        public Task<bool> ShowAsync(string title, Func<Drawer, object> buildContent)
        {
            var stack = new DrawerStack();
            var result = stack.ShowAsync(title, buildContent);
            var view = (AddToBlacklistDrawer)stack.Top!.Content!;
            ShownUsernameBoxText = ((TextBox)view.FindName("UsernameBox")).Text;
            ((Panel)view.Content).Children.OfType<Button>().Single(b => Equals(b.Content, "Kara Listeye Al"))
                .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            return result;
        }

        public bool CloseTop() => false;
    }

    private static string ChannelId() => "UC" + Guid.NewGuid().ToString("N")[..22];

    private static ChatMessageViewModel Chat(string platform, string username, string? displayName) => new(
        new ChatMessage(Guid.NewGuid().ToString("N"), platform, null, username, displayName, null,
            $"selam {Guid.NewGuid():N}", 1000, Array.Empty<string>()), isSenderBlacklisted: false);

    [Fact]
    public void Sohbetten_kara_listeye_alinan_youtube_izleyicisi_handle_ile_gorunur_kimlikle_kaydedilir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var drawers = new ConfirmingDrawers();
            using var h = MainShellTestHarness.Build(drawers: drawers);
            var channelId = ChannelId();

            h.Vm.AddChatSenderToBlacklistCommand.ExecuteAsync(Chat("youtube", channelId, "@ornekkanal"))
                .GetAwaiter().GetResult();

            Assert.Equal("@ornekkanal", drawers.ShownUsernameBoxText);   // kutuda kanal kimliği yok
            var customer = h.CustomerRepo.FindByPlatformAndUsername("youtube", channelId);
            Assert.NotNull(customer);                                     // kimlik kanal kimliği olarak yazıldı
            Assert.True(customer!.IsBlacklisted);
            Assert.Equal("@ornekkanal", customer.DisplayName);
            Assert.Equal("@ornekkanal", customer.Display);                // kara liste sayfasının "Kullanıcı" sütunu
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public void Adi_gelmeyen_youtube_izleyicisinde_kutu_yer_tutucuyu_gosterir_kimlik_yine_kanal_kimligidir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var drawers = new ConfirmingDrawers();
            using var h = MainShellTestHarness.Build(drawers: drawers);
            var channelId = ChannelId();

            h.Vm.AddChatSenderToBlacklistCommand.ExecuteAsync(Chat("youtube", channelId, ""))
                .GetAwaiter().GetResult();

            Assert.Equal("YouTube …" + channelId[^4..], drawers.ShownUsernameBoxText);
            var customer = h.CustomerRepo.FindByPlatformAndUsername("youtube", channelId);
            Assert.True(customer!.IsBlacklisted);
            Assert.DoesNotContain(channelId, customer.Display);
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public void Obur_platformda_kutu_eskisi_gibi_ham_kullanici_adini_gosterir()
    {
        // Öbür platformlar değişmez: görünen ad kullanıcı adından farklı olsa da kutuda kullanıcı adı yazar.
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var drawers = new ConfirmingDrawers();
            using var h = MainShellTestHarness.Build(drawers: drawers);

            h.Vm.AddChatSenderToBlacklistCommand.ExecuteAsync(Chat("instagram", "ornek.hesap", "Görünen Ad"))
                .GetAwaiter().GetResult();

            Assert.Equal("ornek.hesap", drawers.ShownUsernameBoxText);
            var customer = h.CustomerRepo.FindByPlatformAndUsername("instagram", "ornek.hesap");
            Assert.True(customer!.IsBlacklisted);
            Assert.Null(customer.DisplayName);                     // satır eskisi gibi adsız açılır
            Assert.Equal("ornek.hesap", customer.Display);         // kara liste sayfasında eskisi gibi kullanıcı adı
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public void Kuyruk_satirindan_kara_listeye_almada_da_kutu_satirdaki_adi_gosterir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var drawers = new ConfirmingDrawers();
            using var h = MainShellTestHarness.Build(drawers: drawers);
            var channelId = ChannelId();
            h.Vm.ActivePriceText = "199";
            h.Vm.AddChatToQueueAsync(Chat("youtube", channelId, "@ornekkanal")).GetAwaiter().GetResult();
            var row = Assert.Single(h.Vm.PrintQueue);

            h.Vm.AddQueueRowToBlacklistCommand.ExecuteAsync(row).GetAwaiter().GetResult();

            Assert.Equal("@ornekkanal", drawers.ShownUsernameBoxText);
            Assert.True(h.CustomerRepo.FindByPlatformAndUsername("youtube", channelId)!.IsBlacklisted);
        });
        Assert.True(error is null, error);
    }
}
