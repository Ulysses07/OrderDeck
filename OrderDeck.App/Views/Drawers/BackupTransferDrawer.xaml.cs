using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sales;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;

// System.Windows.Controls.Label ile OrderDeck.Core.Sales.Label çakışıyor;
// bu dosyada geçen her "Label" satış etiketi.
using Label = OrderDeck.Core.Sales.Label;

namespace OrderDeck.App.Views.Drawers;

/// <summary>
/// After a parent Label is cancelled, surfaces its tentative-backup Labels so
/// the operator can confirm one as the new real sale. Confirming flips
/// IsTentativeBackup→0 on the existing row and credits customer aggregates
/// retroactively if the spare sticker had already been printed.
///
/// Faz 3'te modal pencereden çekmeceye geçti; gerekçe XAML'in başında.
///
/// <para>Onay düzenleme yönlendiricisinden geçer (spec 2026-10-13 §5.3 "Yedek çekmecesi", <c>confirm-backup</c>):
/// mod Off'ta bugünkü yerel onay, mod On'da devredilmiş yayının yedeği komutla. Çevrimdışıyken sunucu yedeğinin
/// kartı pasif, araç ipucu §5.7. Yönlendirici verilmezse (eski çağıranlar) bugünkü yerel yol.</para>
/// </summary>
public partial class BackupTransferDrawer : UserControl
{
    private readonly ILabelEditor _editor;
    private readonly Drawer _drawer;
    private readonly System.Action<string>? _onConfirmed;

    public ObservableCollection<BackupRowViewModel> Rows { get; } = new();

    private BackupTransferDrawer(
        Drawer drawer, LabelService labels, Label parentLabel, IReadOnlyList<Label> backups,
        System.Action<string>? onConfirmed, ILabelEditor? editor)
    {
        InitializeComponent();
        _drawer = drawer;
        _editor = editor ?? new LocalLabelEditor(labels);
        _onConfirmed = onConfirmed;
        BackupsList.ItemsSource = Rows;

        Subtitle.Text =
            $"İptal edilen etiketin orijinal fiyatı: " +
            $"{parentLabel.Price.ToString("N2", CultureInfo.CurrentCulture)} TL. " +
            "Bir yedek için fiyatı düzenleyip onaylayabilir, ya da kapatıp daha " +
            "sonra dönebilirsin.";

        foreach (var b in backups)
            Rows.Add(BackupRowViewModel.Create(b, _editor));
    }

    /// <summary>Toplu iptal (K3, "Basılanlar"): birden çok etiketin yedekleri TEK çekmecede — her etiket
    /// için ayrı çekmece açılmaz. Her yedek kartının üstünde hangi etiketin yedeği olduğu yazar.</summary>
    private BackupTransferDrawer(
        Drawer drawer, LabelService labels, IReadOnlyList<(Label Parent, IReadOnlyList<Label> Backups)> groups,
        System.Action<string>? onConfirmed, ILabelEditor? editor)
    {
        InitializeComponent();
        _drawer = drawer;
        _editor = editor ?? new LocalLabelEditor(labels);
        _onConfirmed = onConfirmed;
        BackupsList.ItemsSource = Rows;

        Subtitle.Text =
            $"İptal edilen {groups.Count} etiketin yedekleri. Bir yedek için fiyatı düzenleyip " +
            "onaylayabilir, ya da kapatıp daha sonra müşteri detayından dönebilirsin.";

        foreach (var (parent, backups) in groups)
        {
            var header = $"'{CustomerIdentity.NameOf(parent.Platform, parent.Username, parent.DisplayName)}' etiketinin yedeği — orijinal fiyat " +
                         $"{parent.Price.ToString("N2", CultureInfo.CurrentCulture)} TL";
            foreach (var b in backups)
                Rows.Add(BackupRowViewModel.Create(b, _editor, header));
        }
    }

    /// <summary>Çekmece başlığı çağıranda kuruluyor (yedek sayısı orada
    /// biliniyor), gövde yalnız listeyi ve açıklamayı taşıyor.</summary>
    /// <param name="onConfirmed">Yedek onaylandı (Id) — kabuk kuyruktaki kopyayı hemen günceller.</param>
    /// <param name="editor">Düzenleme yönlendiricisi; null = yalnız yerel onay (bugünkü yol).</param>
    public static BackupTransferDrawer Create(
        Drawer drawer, LabelService labels, Label parentLabel, IReadOnlyList<Label> backups,
        System.Action<string>? onConfirmed = null, ILabelEditor? editor = null)
        => new(drawer, labels, parentLabel, backups, onConfirmed, editor);

    /// <summary>Toplu iptalin yedek çekmecesi: birden çok etiketin yedekleri tek listede.</summary>
    /// <param name="onConfirmed">Yedek onaylandı (Id) — kabuk kuyruktaki kopyayı hemen günceller.</param>
    /// <param name="editor">Düzenleme yönlendiricisi; null = yalnız yerel onay (bugünkü yol).</param>
    public static BackupTransferDrawer Create(
        Drawer drawer, LabelService labels, IReadOnlyList<(Label Parent, IReadOnlyList<Label> Backups)> groups,
        System.Action<string>? onConfirmed = null, ILabelEditor? editor = null)
        => new(drawer, labels, groups, onConfirmed, editor);

    /// <summary>Olay işleyicisi: <see cref="BackupRowViewModel.PromoteAsync"/> hatayı kartın satırına yazar, fırlatmaz.</summary>
    private async void OnPromote(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        if (btn.DataContext is not BackupRowViewModel row) return;
        await row.PromoteAsync(_editor, _onConfirmed);
    }
}

/// <summary>Per-row VM so price text + "promoted" toggle are independent.</summary>
public sealed partial class BackupRowViewModel : ObservableObject
{
    /// <summary>The tentative-backup Label this row represents.</summary>
    public Label Backup { get; }

    [ObservableProperty] private string _priceText;
    [ObservableProperty] private bool _isActionable = true;
    [ObservableProperty] private string _actionButtonText = "Onayla";
    [ObservableProperty] private string? _errorText;

    /// <summary>"Onayla"nın araç ipucu: sunucu yedeği çevrimdışıyken kart pasif ve sebebi burada (§5.7); yoksa null.</summary>
    [ObservableProperty] private string? _actionToolTip;

    /// <summary>Toplu iptalde kartın hangi etiketin yedeği olduğu; tek etiketli çekmecede null.</summary>
    public string? GroupHeader { get; init; }

    /// <summary>Kartı kurar; yedeğin onayı şu an sunucu istiyor ve sunucu kullanılamıyorsa kart pasif, sebep araç
    /// ipucunda (<see cref="ILabelEditor.EditBlockedReason"/>).</summary>
    public static BackupRowViewModel Create(Label backup, ILabelEditor editor, string? groupHeader = null)
    {
        var row = new BackupRowViewModel(backup) { GroupHeader = groupHeader };
        if (editor.EditBlockedReason([backup.Id]) is { } reason)
        {
            row.IsActionable = false;
            row.ActionToolTip = reason;
        }
        return row;
    }

    /// <summary>Kartta görünen tanıtıcı (<see cref="CustomerIdentity.HandleOf"/>): öbür platformlarda eskisi gibi
    /// kullanıcı adı, kanal kimlikli YouTube yedeğinde handle (kimliğin kendisi değil).</summary>
    public string DisplayName => CustomerIdentity.HandleOf(Backup.Platform, Backup.Username, Backup.DisplayName);
    public string MessageText => string.IsNullOrEmpty(Backup.MessageText) ? "—" : Backup.MessageText;

    /// <summary>Marka ikonu şablonunu seçen ayrım — kartın DataContext'i bu VM
    /// olduğu için etiketteki değeri buradan yüzeye çıkarıyoruz.</summary>
    public string Platform => Backup.Platform;

    public BackupRowViewModel(Label backup)
    {
        Backup = backup;
        _priceText = backup.Price.ToString("N2", CultureInfo.CurrentCulture);
    }

    /// <summary>0 TL ikinci "Onayla"yı bekliyor (düğme "Evet, 0 TL" olur).</summary>
    private bool _zeroConfirmPending;

    /// <summary>Kartın fiyatı — FİYAT kutusuyla AYNI kural (K8; eskiden burada Türkçe biçim önce
    /// deneniyordu, kutuda ise tersi — aynı metin iki ekranda iki farklı fiyattı). Eksi ya da okunamayan
    /// fiyat satır içi reddedilir; 0 TL, kutudaki gibi satır içi onaylanır: ilk tıklama sorar, ikincisi
    /// yazar. Yazılacak fiyat ya da (hata/onay bekleniyor) null.</summary>
    public decimal? ReadPrice()
    {
        var parsed = PriceInput.Parse(PriceText);
        if (!parsed.IsOk)
        {
            ErrorText = parsed.Status == PriceInputStatus.Negative
                ? "Fiyat eksi olamaz."
                : "Geçerli bir fiyat gir (örn: 250 veya 250,00).";
            return null;
        }
        if (parsed.Value == 0m && !_zeroConfirmPending)
        {
            _zeroConfirmPending = true;
            ErrorText = "Fiyat 0 TL — doğruysa tekrar onayla.";
            ActionButtonText = "Evet, 0 TL";
            return null;
        }
        return parsed.Value;
    }

    partial void OnPriceTextChanged(string value)
    {
        if (!_zeroConfirmPending) return;
        _zeroConfirmPending = false;
        ErrorText = null;
        ActionButtonText = "Onayla";
    }

    public void MarkPromoted()
    {
        IsActionable = false;
        ActionButtonText = "Onaylandı";
        ErrorText = null;
    }

    /// <summary>Kartın "Onayla"sı: fiyat okunur (<see cref="ReadPrice"/>), yedek onaylanır
    /// (<paramref name="confirm"/>), sonra <paramref name="confirmed"/> bildirilir — kabuk yedeğin
    /// kuyruktaki kopyasını HEMEN günceller. Çekmece açıkken de kuyruk görünüyor; kopya çekmece kapanınca
    /// güncellenseydi arada eski fiyat görünürdü (kâğıt baskıdan hemen önce veritabanından okunur, §5.6). Hata
    /// MessageBox değil, kartın kendi satırı (spec §6: hiçbir şey pop-up değil).</summary>
    public void Promote(System.Action<string, decimal> confirm, System.Action<string>? confirmed)
    {
        if (ReadPrice() is not { } price) return;
        try
        {
            confirm(Backup.Id, price);
        }
        catch (System.Exception ex)
        {
            ErrorText = $"Yedek onaylanamadı: {ex.Message}";
            return;
        }
        MarkPromoted();
        confirmed?.Invoke(Backup.Id);
    }

    /// <summary>
    /// <see cref="Promote"/>'un yönlendiricili hâli (spec 2026-10-13 §5.3): onay <see cref="ILabelEditor"/>'den geçer —
    /// mod Off'ta bugünkü yerel onay (eşzamanlı biter), mod On'da gerekirse <c>confirm-backup</c> komutu. Komut
    /// sürerken kart pasif (çift tıklama ikinci komut göndermesin). Ret ya da hata kartın kendi satırında; kart yeniden
    /// denenebilir, bildirim gitmez. Fırlatmaz.
    /// </summary>
    public async Task PromoteAsync(ILabelEditor editor, System.Action<string>? confirmed)
    {
        if (ReadPrice() is not { } price) return;
        IsActionable = false;
        try
        {
            var result = await editor.ConfirmBackupAsync(Backup.Id, price);
            if (result.HasProblems)
            {
                ErrorText = result.ProblemText;
                IsActionable = true;
                return;
            }
        }
        catch (System.Exception ex)
        {
            ErrorText = $"Yedek onaylanamadı: {ex.Message}";
            IsActionable = true;
            return;
        }
        MarkPromoted();
        confirmed?.Invoke(Backup.Id);
    }
}
