using System.Windows;
using System.Windows.Controls;
using OrderDeck.App.Services.Drawers;

namespace OrderDeck.App.Views.Drawers;

public partial class AddToBlacklistDrawer : UserControl
{
    /// <summary>Prefilled = kullanıcı sohbetten/kuyruktan geldi, kimliği
    /// değiştirilemez; Manual = operatör elle yazıyor.</summary>
    public enum DrawerMode { Prefilled, Manual }

    private readonly Drawer _drawer;
    private readonly DrawerMode _mode;
    private readonly string _prefilledUsername;

    /// <summary>Onaylandıysa okunacak sonuçlar. Çekmece kapandıktan sonra
    /// çağıran bu view örneğinden alır (Drawer sonuç taşımıyor).
    /// <see cref="UsernameText"/> kimliktir: Prefilled kipte kutuda görünen ad
    /// değil, çağıranın verdiği kullanıcı adı döner.</summary>
    public string PlatformText { get; private set; } = "instagram";
    public string UsernameText { get; private set; } = "";
    public string? ReasonText { get; private set; }

    private AddToBlacklistDrawer(
        Drawer drawer, DrawerMode mode, string? platform, string? username, string? shownName)
    {
        InitializeComponent();
        _drawer = drawer;
        _mode = mode;
        _prefilledUsername = username ?? "";

        // Prefilled kipte kutu salt okunur ve yalnız "kim" olduğunu söyler: satırın tanıtıcısı basılır
        // (öbür platformlarda kullanıcı adının kendisi; YouTube'da kimlik kanal kimliğidir, operatöre
        // anlamsız, onun yerine handle). Kimlik ayrı tutulur.
        UsernameBox.Text = mode == DrawerMode.Prefilled && !string.IsNullOrWhiteSpace(shownName)
            ? shownName
            : _prefilledUsername;
        var target = platform ?? "instagram";
        foreach (ComboBoxItem item in PlatformBox.Items)
        {
            if ((item.Content as string) == target)
            {
                PlatformBox.SelectedItem = item;
                break;
            }
        }
        if (PlatformBox.SelectedItem is null && PlatformBox.Items.Count > 0)
            PlatformBox.SelectedIndex = 0;

        UsernameBox.IsReadOnly = mode == DrawerMode.Prefilled;
        PlatformBox.IsEnabled = mode == DrawerMode.Manual;

        Loaded += (_, _) =>
        {
            if (mode == DrawerMode.Manual) UsernameBox.Focus();
            else ReasonBox.Focus();
        };
    }

    /// <param name="shownName">Prefilled kipte kutuda gösterilecek tanıtıcı (satırın handle'ı). Boşsa
    /// kullanıcı adı gösterilir. Manual kipte yok sayılır: orada kutuyu operatör yazar.</param>
    public static AddToBlacklistDrawer Create(
        Drawer drawer, DrawerMode mode, string? platform = null, string? username = null,
        string? shownName = null)
        => new(drawer, mode, platform, username, shownName);

    private void OnSave(object sender, RoutedEventArgs e)
    {
        // Prefilled: kimlik çağıranın verdiği kullanıcı adıdır, kutudaki görünen ad değil.
        var username = _mode == DrawerMode.Prefilled ? _prefilledUsername.Trim() : UsernameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(username))
        {
            WarningText.Text = "Kullanıcı adı boş olamaz.";
            WarningText.Visibility = Visibility.Visible;
            UsernameBox.Focus();
            return;
        }

        UsernameText = username;
        ReasonText = string.IsNullOrWhiteSpace(ReasonBox.Text) ? null : ReasonBox.Text.Trim();
        PlatformText = (PlatformBox.SelectedItem as ComboBoxItem)?.Content as string ?? "instagram";

        _drawer.Close(true);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => _drawer.Close(false);
}
