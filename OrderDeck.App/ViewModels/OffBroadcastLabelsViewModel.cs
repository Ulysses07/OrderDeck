using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;

namespace OrderDeck.App.ViewModels;

/// <summary>
/// "Basılmamış yayın dışı etiketler" çekmecesi (plan 2026-12-18 W04; tasarım §6 "Masaüstü ekranları"). Sunucunun günlük
/// yayın dışı oturumlarına yazılmış, akışla inmiş ve henüz hiçbir bilgisayarda basılmamış satırlar
/// (<c>LabelRepository.GetUnprintedOffBroadcast</c>); gün ve müşteriye göre gruplu, çoklu seçimli. "Kuyruğa ekle"
/// seçilenleri yazdırma kuyruğuna alır (kabuk kimlikle tekilleştirir); basım kuyruğun bugünkü yolundan
/// (<c>mark-printed</c>) geçer. Kabuk her akış uygulamasından, baskıdan ve kuyruğa eklemeden sonra
/// <see cref="Load"/>'u çağırır: başka bilgisayarda basılan ya da iptal edilen satır düşer, seçim kimlikle korunur.
/// </summary>
public sealed partial class OffBroadcastLabelsViewModel : ViewModelBase
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    private readonly Func<IReadOnlyList<Label>> _load;
    private readonly Func<string, string?> _dayOfSession;
    private readonly Func<string, bool> _isQueued;
    private readonly Func<IReadOnlyList<string>, int> _enqueue;

    /// <param name="load">Basılmamış yayın dışı satırlar, gün ve eklenme sırasıyla.</param>
    /// <param name="dayOfSession">Oturumun yayın dışı günü (<c>yyyy-MM-dd</c>).</param>
    /// <param name="isQueued">Satır yazdırma kuyruğunda mı.</param>
    /// <param name="enqueue">Kimlikleri kuyruğa alır, eklenen satır sayısını döner.</param>
    public OffBroadcastLabelsViewModel(Func<IReadOnlyList<Label>> load, Func<string, string?> dayOfSession,
        Func<string, bool> isQueued, Func<IReadOnlyList<string>, int> enqueue)
    {
        _load = load;
        _dayOfSession = dayOfSession;
        _isQueued = isQueued;
        _enqueue = enqueue;
    }

    /// <summary>Gün → müşteri → satır; günler eskiden yeniye.</summary>
    public ObservableCollection<OffBroadcastLabelDayGroup> Days { get; } = new();

    /// <summary>Bütün satırlar görünüm sırasıyla (gün, müşteri, eklenme).</summary>
    public IReadOnlyList<OffBroadcastLabelRowViewModel> Rows { get; private set; } = [];

    /// <summary>Seçili ve henüz kuyrukta olmayan satırlar, görünüm sırasıyla.</summary>
    public IReadOnlyList<string> SelectedIds =>
        Rows.Where(r => r.IsSelected && r.CanSelect).Select(r => r.Id).ToList();

    public int SelectedCount => SelectedIds.Count;
    public bool HasSelection => SelectedCount > 0;
    public string AddToQueueLabel => $"Kuyruğa ekle ({SelectedCount})";
    public bool IsEmpty => Rows.Count == 0;

    /// <summary>Kuyrukta olmayan her satır seçiliyse "Seçimi kaldır", değilse "Tümünü seç".</summary>
    public string ToggleAllLabel => AllSelected ? "Seçimi kaldır" : "Tümünü seç";
    public bool CanToggleAll => Rows.Any(r => r.CanSelect);

    private bool AllSelected => Rows.Any(r => r.CanSelect) && Rows.Where(r => r.CanSelect).All(r => r.IsSelected);

    /// <summary>Son işlemin satır içi sonucu ("2 etiket kuyruğa eklendi."); null = yok.</summary>
    [ObservableProperty] private string? _message;

    /// <summary>Kabuk listeyi kapatmak istiyor: canlı yayın başladı (liste yalnız yayın dışında açılır). Görünüm
    /// çekmeceyi kapatır.</summary>
    public event EventHandler? CloseRequested;

    internal void RequestClose() => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Listeyi veritabanından yeniden kurar. Seçim kimlikle korunur; kuyruğa girmiş satır seçilemez.</summary>
    public void Load()
    {
        var selected = Rows.Where(r => r.IsSelected).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var row in Rows) row.PropertyChanged -= OnRowChanged;

        var days = new Dictionary<string, string?>(StringComparer.Ordinal);
        var all = new List<OffBroadcastLabelRowViewModel>();
        Days.Clear();
        // Depo gün ve eklenme sırasıyla verir: GroupBy ilk görülme sırasını korur.
        foreach (var day in _load().GroupBy(l => DayOf(l.SessionId, days) ?? "", StringComparer.Ordinal))
        {
            var customers = new List<OffBroadcastLabelCustomerGroup>();
            foreach (var customer in day.GroupBy(l => l.CustomerId, StringComparer.Ordinal))
            {
                var rows = customer
                    .Select(l => new OffBroadcastLabelRowViewModel(l, _isQueued(l.Id)))
                    .ToList();
                foreach (var row in rows) row.IsSelected = row.CanSelect && selected.Contains(row.Id);
                customers.Add(new OffBroadcastLabelCustomerGroup(customer.Key, NameOf(customer.First()), rows));
                all.AddRange(rows);
            }
            Days.Add(new OffBroadcastLabelDayGroup(day.Key, DayTitle(day.Key), customers));
        }

        Rows = all;
        foreach (var row in Rows) row.PropertyChanged += OnRowChanged;
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(IsEmpty));
        NotifySelection();
    }

    /// <summary>"Kuyruğa ekle": seçilenleri kuyruğa alır, seçimi temizler. Eklenen satır sayısını döner.</summary>
    public int AddToQueue()
    {
        var ids = SelectedIds;
        if (ids.Count == 0)
        {
            Message = "Önce etiket seç.";
            return 0;
        }
        var added = _enqueue(ids);   // kabuk listeyi yeniden okur: eklenenler "Kuyrukta" görünür
        foreach (var row in Rows) row.IsSelected = false;
        Message = added > 0
            ? $"{added} etiket kuyruğa eklendi."
            : "Seçilen etiketler kuyruğa eklenemedi: basılmış, iptal edilmiş ya da zaten kuyrukta.";
        return added;
    }

    /// <summary>"Tümünü seç" / "Seçimi kaldır" (kuyrukta olmayan satırlar).</summary>
    public void ToggleAll()
    {
        var select = !AllSelected;
        foreach (var row in Rows.Where(r => r.CanSelect)) row.IsSelected = select;
    }

    private string? DayOf(string sessionId, Dictionary<string, string?> days)
    {
        if (!days.TryGetValue(sessionId, out var day)) days[sessionId] = day = _dayOfSession(sessionId);
        return day;
    }

    private static string NameOf(Label label)
        => CustomerIdentity.NameOf(label.Platform, label.Username, label.DisplayName);

    /// <summary>"17.12.2026 Perşembe"; gün okunamazsa "Gün bilinmiyor".</summary>
    private static string DayTitle(string day)
        => DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("dd.MM.yyyy dddd", Tr)
            : "Gün bilinmiyor";

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OffBroadcastLabelRowViewModel.IsSelected)) NotifySelection();
    }

    private void NotifySelection()
    {
        OnPropertyChanged(nameof(SelectedIds));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(AddToQueueLabel));
        OnPropertyChanged(nameof(ToggleAllLabel));
        OnPropertyChanged(nameof(CanToggleAll));
    }
}

/// <summary>Listenin bir günü: başlık ve o günün müşterileri.</summary>
public sealed record OffBroadcastLabelDayGroup(
    string Day, string Title, IReadOnlyList<OffBroadcastLabelCustomerGroup> Customers);

/// <summary>Bir günde bir müşterinin satırları.</summary>
public sealed record OffBroadcastLabelCustomerGroup(
    string CustomerId, string Name, IReadOnlyList<OffBroadcastLabelRowViewModel> Rows);

/// <summary>Listenin satırı: kod, mesaj, fiyat, eklenme saati; kuyruktaysa seçilemez.</summary>
public sealed partial class OffBroadcastLabelRowViewModel : ObservableObject
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public OffBroadcastLabelRowViewModel(Label label, bool isQueued)
    {
        Label = label;
        IsQueued = isQueued;
    }

    public Label Label { get; }
    public string Id => Label.Id;
    public string CodeText => string.IsNullOrWhiteSpace(Label.Code) ? "Kodsuz" : Label.Code!;
    public string MessageText => Label.MessageText;
    public decimal Price => Label.Price;
    public string TimeText => DateTimeOffset.FromUnixTimeSeconds(Label.AddedAt).ToLocalTime().ToString("HH:mm", Tr);

    /// <summary>Satır yazdırma kuyruğunda: yeniden eklenmez.</summary>
    public bool IsQueued { get; }
    public bool CanSelect => !IsQueued;

    [ObservableProperty] private bool _isSelected;
}
