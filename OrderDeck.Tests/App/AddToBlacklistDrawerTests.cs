using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Views.Drawers;

namespace OrderDeck.Tests.App;

/// <summary>
/// "Kara Listeye Al" çekmecesinin kimlik kutusu (ortak sözleşme 2026-12-19): sohbetten/kuyruktan açıldığında
/// (Prefilled) kutu salt okunurdur ve satırda görünen adı gösterir; kimlik çağıranın verdiği kullanıcı adıdır ve
/// kutudan okunmaz. YouTube'da kullanıcı adı kanal kimliğidir: ekrana basılmaz, ama kara listeye o yazılır.
/// </summary>
public class AddToBlacklistDrawerTests
{
    private static string ChannelId() => "UC" + Guid.NewGuid().ToString("N")[..22];

    private static void Save(AddToBlacklistDrawer view) =>
        ((Panel)view.Content).Children.OfType<Button>().Single(b => Equals(b.Content, "Kara Listeye Al"))
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    [Fact]
    public void Prefilled_kipte_kutu_gorunen_adi_gosterir_kimlik_kullanici_adi_kalir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var channelId = ChannelId();
            var stack = new DrawerStack();
            AddToBlacklistDrawer? view = null;
            var result = stack.ShowAsync("Kara Listeye Al", d => view = AddToBlacklistDrawer.Create(
                d, AddToBlacklistDrawer.DrawerMode.Prefilled, "youtube", channelId, "@ornekkanal"));
            var box = Assert.IsType<TextBox>(view!.FindName("UsernameBox"));

            Assert.Equal("@ornekkanal", box.Text);
            Assert.True(box.IsReadOnly);

            Save(view);

            Assert.True(result.IsCompletedSuccessfully && result.Result);
            Assert.Equal(channelId, view.UsernameText);
            Assert.Equal("youtube", view.PlatformText);
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public void Prefilled_kipte_gorunen_ad_verilmezse_kutu_kullanici_adini_gosterir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var stack = new DrawerStack();
            AddToBlacklistDrawer? view = null;
            stack.ShowAsync("Kara Listeye Al", d => view = AddToBlacklistDrawer.Create(
                d, AddToBlacklistDrawer.DrawerMode.Prefilled, "instagram", "ornek.hesap"));

            Assert.Equal("ornek.hesap", Assert.IsType<TextBox>(view!.FindName("UsernameBox")).Text);

            Save(view);

            Assert.Equal("ornek.hesap", view.UsernameText);
        });
        Assert.True(error is null, error);
    }

    [Fact]
    public void Manual_kipte_kimlik_operatorun_yazdigidir()
    {
        var error = ThemeTestHost.RunOnSta(() =>
        {
            var stack = new DrawerStack();
            AddToBlacklistDrawer? view = null;
            stack.ShowAsync("Kara Listeye Al", d => view = AddToBlacklistDrawer.Create(
                d, AddToBlacklistDrawer.DrawerMode.Manual));
            var box = Assert.IsType<TextBox>(view!.FindName("UsernameBox"));
            Assert.False(box.IsReadOnly);

            box.Text = "  ornek.hesap ";
            Save(view);

            Assert.Equal("ornek.hesap", view.UsernameText);
        });
        Assert.True(error is null, error);
    }
}
