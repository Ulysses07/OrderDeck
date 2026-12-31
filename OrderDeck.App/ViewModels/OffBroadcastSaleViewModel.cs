using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OrderDeck.App.Services.Sales;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Shared.Text;

namespace OrderDeck.App.ViewModels;

/// <summary>
/// Müşteri kartının "Ürün ekle" çekmecesi: yayın dışı satış (plan 2026-12-18 W06; tasarım §6 "Masaüstü ekranları").
/// Ürün yerel katalog kopyasında aranır (<see cref="CatalogReplicaRepository.SearchForSale"/>: SK kodu, ad, tam
/// barkod); beden barkoduyla bulunan ürünün bedeni seçili gelir, ürün barkoduyla bulunanda beden seçilmez. Her satır
/// katalog fiyatıyla gelir ve değiştirilebilir. Boş,
/// okunamayan ya da eksi fiyat gönderilmez, 0 TL yalnız satırın açık onayıyla gider, eksenli üründe beden seçilmeden
/// gönderilmez. Satırlar tek <c>add-sale</c> niyetiyle yönlendiriciden gider
/// (<see cref="ILabelEditor.AddOffBroadcastSaleAsync"/>); yerel yazım ve çevrimdışı kuyruk yok.
/// <para>Kayıt sürerken form kilitlidir ve ikinci tıklama yeni niyet açmaz. Sonucu bilinmeyen niyet satır içi hatayla
/// "Tekrar dene"ye kalır; çözülene kadar satırlar düzenlenmez, çünkü "Tekrar dene" gösterilen satışı aynen (aynı
/// komut ve sipariş kimlikleriyle) gönderir. Satış stok yazar: sonucu bilinmeden ikinci kez denenmez.</para>
/// </summary>
public sealed partial class OffBroadcastSaleViewModel : ViewModelBase
{
    /// <summary>Tek komutun en çok satırı (sunucunun <c>AddSaleCommandHandler.MaxItems</c>'ı).</summary>
    public const int MaxLines = 50;

    /// <summary>Aynı müşterinin önceki, sonucu bilinmeyen satışı "Tekrar dene" ile kaydedildi; bu çekmecenin satırları
    /// henüz gönderilmedi.</summary>
    public const string EarlierSaleSaved = "Önceki satış kaydedildi. Bu satışı şimdi kaydedebilirsin.";

    private const string SearchFailed = "Katalog okunamadı; aramayı yeniden dene.";

    private readonly string _customerId;
    private readonly CatalogReplicaRepository _catalog;
    private readonly ILabelEditor _editor;
    private readonly ILogger? _log;

    /// <summary>Sonucu bilinmeyen niyet ve bu çekmecenin satırlarını taşıyıp taşımadığı. false: aynı müşterinin daha
    /// önceki, çözülmemiş satışı — yönlendirici bu satırlar için yeni niyet açmadı
    /// (<see cref="SalesCommandMessages.OffBroadcastSalePending"/>).</summary>
    private (SalesCommandIntent Intent, bool OwnLines)? _unresolved;

    /// <param name="customerId">Satışın yazılacağı yerel müşteri kimliği (kişinin satış hesabı, spec 2026-12-21 §7.2);
    /// sunucu asıl kayda uygulama anında çözer.</param>
    /// <param name="saleAccount">Satış hesabının hesap metni ("Instagram @kullanici"); verilirse çekmece hesabı yazar
    /// (<see cref="SaleAccountText"/>).</param>
    public OffBroadcastSaleViewModel(string customerId, CatalogReplicaRepository catalog, ILabelEditor editor,
        ILogger? log = null, string? saleAccount = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(customerId);
        _customerId = customerId;
        _catalog = catalog;
        _editor = editor;
        _log = log;
        SaleAccountText = saleAccount is null ? null : $"Satış {saleAccount} hesabına yazılır.";
        Lines.CollectionChanged += OnLinesChanged;
    }

    /// <summary>"Satış {Platform @hesap} hesabına yazılır." (spec 2026-12-21 §7.2): seçici yok, kural belirlenimli; metin
    /// hesabı gösterir. Hesap verilmediyse null.</summary>
    public string? SaleAccountText { get; }

    /// <summary>Arama kutusu: SK kodu, ürün adı ya da barkod. Her değişiklikte yerel kopyada aranır.</summary>
    [ObservableProperty] private string _searchText = "";

    /// <summary>Aramanın sonuçları; beden barkoduyla bulunanda eşleşen beden (ürün barkoduyla bulunanda yok).</summary>
    public ObservableCollection<OffBroadcastSaleSearchResult> Results { get; } = new();

    /// <summary>Arama yapıldı ve ürün bulunamadı.</summary>
    [ObservableProperty] private bool _noResults;

    /// <summary>Satılacak satırlar, gönderilecek sırayla.</summary>
    public ObservableCollection<OffBroadcastSaleLine> Lines { get; } = new();

    public bool HasLines => Lines.Count > 0;

    public string SaveLabel => Lines.Count == 0 ? "Kaydet" : $"Kaydet ({Lines.Count} ürün)";

    /// <summary>Gönderim sürüyor: form kilitli, çekmece kapanmaz.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(RetryCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveLineCommand))]
    private bool _isSaving;

    /// <summary>Bu çekmecenin satışının sonucu bilinmiyor: satırlar düzenlenmez, yalnız "Tekrar dene".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveLineCommand))]
    private bool _isLocked;

    /// <summary>Sonucu bilinmeyen bir niyet var: "Tekrar dene" görünür.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RetryCommand))]
    private bool _hasUnresolved;

    /// <summary>Bu çekmecenin satırları sunucuya yazıldı.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveLineCommand))]
    private bool _isSaved;

    /// <summary>Arama ve satırlar düzenlenebilir mi.</summary>
    public bool CanEdit => !IsSaving && !IsLocked && !IsSaved;

    /// <summary>Satır içi hata (kayıt yapılamadı, sonucu bilinmiyor, katalog okunamadı); yoksa null. Pop-up yok.</summary>
    [ObservableProperty] private string? _error;

    /// <summary>Satır içi bilgi (önceki satış kaydedildi); yoksa null.</summary>
    [ObservableProperty] private string? _info;

    /// <summary>Bu çekmecenin satışında yerele yazılmış etiketler (yanıtın satırları, istek sırasıyla).</summary>
    public IReadOnlyList<Label> Added { get; private set; } = [];

    /// <summary>Sunucu bir yayın dışı satış yazdı (bu çekmecenin ya da aynı müşterinin önceki, sonucu bilinmeyen
    /// satışı): kart etiket listesini yeniler. Çekmece yalnız <see cref="IsSaved"/>'te kapanır.</summary>
    public event EventHandler? LabelsAdded;

    // ── arama ──────────────────────────────────────────────────────────────

    partial void OnSearchTextChanged(string value) => Search(value);

    private void Search(string text)
    {
        Results.Clear();
        NoResults = false;
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var products = _catalog.SearchForSale(text);
            // Barkod eşleşmesi ham ve tam: bulunan varyant etkin ve sonuçtaki ürünün ise o beden seçili gelir.
            var variant = products.Count == 0 ? null : _catalog.FindVariantByBarcode(text, activeOnly: true);
            foreach (var product in products)
                Results.Add(new OffBroadcastSaleSearchResult(product,
                    variant is { IsActive: true } v && v.ProductId == product.Id ? v.Id : null));
            NoResults = products.Count == 0
                && SearchNormalizer.Normalize(text).Length >= CatalogReplicaRepository.MinSaleQueryLength;
            if (Error == SearchFailed) Error = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogWarning(ex, "Yayın dışı satış: yerel katalog aranamadı");
            Error = SearchFailed;
        }
    }

    // ── satırlar ───────────────────────────────────────────────────────────

    private bool CanAdd(OffBroadcastSaleSearchResult? result) => result is not null && CanEdit;

    /// <summary>Sonucu satır olarak ekler (aynı ürün iki kez eklenebilir: iki adet). Eksenli üründe yalnız etkin
    /// bedenler sunulur; beden barkoduyla bulunanda o beden seçilidir, ürün barkoduyla bulunanda beden seçilmez. Arama
    /// temizlenir.</summary>
    [RelayCommand(CanExecute = nameof(CanAdd))]
    private void Add(OffBroadcastSaleSearchResult? result)
    {
        if (result is null || !CanEdit) return;
        if (Lines.Count >= MaxLines)
        {
            Error = $"Tek seferde en çok {MaxLines} ürün eklenir.";
            return;
        }
        try
        {
            var variants = _catalog.GetVariants(result.Product.Id).Where(v => v.IsActive).ToList();
            Lines.Add(new OffBroadcastSaleLine(result.Product, variants, result.MatchedVariantId));
            Info = null;
            if (Error == SearchFailed) Error = null;
            SearchText = "";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogWarning(ex, "Yayın dışı satış: ürünün bedenleri okunamadı");
            Error = SearchFailed;
        }
    }

    private bool CanRemoveLine(OffBroadcastSaleLine? line) => line is not null && CanEdit;

    [RelayCommand(CanExecute = nameof(CanRemoveLine))]
    private void RemoveLine(OffBroadcastSaleLine? line)
    {
        if (line is null || !CanEdit) return;
        Lines.Remove(line);
    }

    private void OnLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
            foreach (OffBroadcastSaleLine line in e.OldItems) line.PropertyChanged -= OnLineChanged;
        if (e.NewItems is not null)
            foreach (OffBroadcastSaleLine line in e.NewItems) line.PropertyChanged += OnLineChanged;
        OnPropertyChanged(nameof(HasLines));
        OnPropertyChanged(nameof(SaveLabel));
        SaveCommand.NotifyCanExecuteChanged();
    }

    private void OnLineChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OffBroadcastSaleLine.IsValid)) SaveCommand.NotifyCanExecuteChanged();
    }

    // ── kayıt ──────────────────────────────────────────────────────────────

    private bool CanSave() =>
        !IsSaving && !IsSaved && !IsLocked && Lines.Count > 0 && Lines.All(l => l.IsValid);

    /// <summary>Satırları tek niyetle gönderir. Geçersiz satır varken ya da gönderim sürerken (ikinci tıklama) hiçbir
    /// şey göndermez.</summary>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAsync()
    {
        if (!CanSave()) return Task.CompletedTask;
        var request = new SalesOffBroadcastSaleRequest(_customerId, Lines.Select(l => l.ToRequestLine()).ToList());
        return SendAsync(request, resend: null);
    }

    private bool CanRetry() => !IsSaving && HasUnresolved;

    /// <summary>Sonucu bilinmeyen niyeti aynen (aynı komut ve sipariş kimlikleriyle) yeniden gönderir.</summary>
    [RelayCommand(CanExecute = nameof(CanRetry))]
    private Task RetryAsync()
    {
        if (!CanRetry() || _unresolved is not { } unresolved) return Task.CompletedTask;
        // Yeniden gönderimde yönlendirici yalnız müşteri anahtarını okur; niyetin yükü aynen gider.
        return SendAsync(new SalesOffBroadcastSaleRequest(_customerId, []), unresolved.Intent);
    }

    private async Task SendAsync(SalesOffBroadcastSaleRequest request, SalesCommandIntent? resend)
    {
        var resendingOther = resend is not null && _unresolved is { OwnLines: false };
        IsSaving = true;
        Error = null;
        Info = null;
        SalesOffBroadcastSaleResult result;
        try
        {
            result = await _editor.AddOffBroadcastSaleAsync(request, resend);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogWarning(ex, "Yayın dışı satış gönderilemedi ({ErrorType})", ex.GetType().Name);
            Error = SalesCommandMessages.Failed;
            return;
        }
        finally
        {
            IsSaving = false;
        }

        if (result.Error is null)
        {
            SetUnresolved(null);
            if (resendingOther)
            {
                Info = EarlierSaleSaved;
            }
            else
            {
                Added = result.Added;
                IsSaved = true;
            }
            RaiseLabelsAdded();
            return;
        }

        Error = result.Error;
        if (result.Resend is { } unknown)
        {
            // Bu çekmecenin ilk gönderimi ya da onun tekrarı → kendi satırları; yönlendiricinin "önceki satış
            // bilinmiyor" retti → aynı müşterinin başka satışı.
            var own = resend is not null
                ? _unresolved?.OwnLines ?? true
                : result.Error != SalesCommandMessages.OffBroadcastSalePending;
            SetUnresolved((unknown, own));
        }
        else if (resend is not null)
        {
            // Yeniden gönderilen niyet kesin reddedildi: yönlendirici onu bıraktı.
            SetUnresolved(null);
        }
    }

    private void SetUnresolved((SalesCommandIntent Intent, bool OwnLines)? unresolved)
    {
        _unresolved = unresolved;
        HasUnresolved = unresolved is not null;
        IsLocked = unresolved is { OwnLines: true };
    }

    private void RaiseLabelsAdded()
    {
        try
        {
            LabelsAdded?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.LogWarning(ex, "Yayın dışı satış: kart yenilenemedi ({ErrorType})", ex.GetType().Name);
        }
    }
}

/// <summary>Arama sonucunun bir ürünü; <paramref name="MatchedVariantId"/> beden barkoduyla bulunan etkin beden, ürün
/// barkoduyla bulunanda <c>null</c>.</summary>
public sealed record OffBroadcastSaleSearchResult(CatalogProduct Product, string? MatchedVariantId)
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public string ProductId => Product.Id;
    public string Code => Product.Code;
    public string Name => Product.Name;
    public string PriceText => Product.DefaultPrice.ToString("N2", Tr) + " TL";
}

/// <summary>Eksenli ürünün satılabilir (etkin) bir bedeni; <paramref name="Text"/> eksen değerleri ("Siyah / M").</summary>
public sealed record OffBroadcastSaleVariantOption(string Id, string Text);

/// <summary>
/// "Ürün ekle" çekmecesinin bir satırı: ürün, eksenli üründe beden, fiyat. Fiyat katalog fiyatıyla gelir ve
/// <see cref="PriceInput"/> ile okunur (FİYAT kutusuyla aynı kural). Fiyat değişince 0 TL onayı düşer.
/// </summary>
public sealed partial class OffBroadcastSaleLine : ObservableObject
{
    internal OffBroadcastSaleLine(CatalogProduct product, IReadOnlyList<CatalogVariant> activeVariants,
        string? matchedVariantId)
    {
        ProductId = product.Id;
        Code = product.Code;
        Name = product.Name;
        // Eksen kararı yayın kodu çözümüyle aynı: ürünün hiç ekseni yoksa sipariş varyantsız yazılır.
        HasAxis = product.Axis1Name is not null || product.Axis2Name is not null;
        AxisName = string.Join(" / ", new[] { product.Axis1Name, product.Axis2Name }
            .Where(n => !string.IsNullOrWhiteSpace(n)));
        Variants = HasAxis
            ? activeVariants.Select(v => new OffBroadcastSaleVariantOption(v.Id, VariantText(v))).ToList()
            : [];
        _selectedVariant = Variants.FirstOrDefault(v => v.Id == matchedVariantId);
        _priceText = PriceInput.Format(product.DefaultPrice);
    }

    public string ProductId { get; }
    public string Code { get; }
    public string Name { get; }

    /// <summary>Eksenli ürün: beden seçilmeden satılmaz.</summary>
    public bool HasAxis { get; }

    /// <summary>Eksenlerin adı ("Beden", "Renk / Beden").</summary>
    public string AxisName { get; }

    /// <summary>Etkin bedenler, katalog sırasıyla; eksensiz üründe boş.</summary>
    public IReadOnlyList<OffBroadcastSaleVariantOption> Variants { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Problem))]
    [NotifyPropertyChangedFor(nameof(IsValid))]
    private OffBroadcastSaleVariantOption? _selectedVariant;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsZeroPrice))]
    [NotifyPropertyChangedFor(nameof(Problem))]
    [NotifyPropertyChangedFor(nameof(IsValid))]
    private string _priceText;

    /// <summary>0 TL'nin açık onayı; fiyat her değiştiğinde düşer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Problem))]
    [NotifyPropertyChangedFor(nameof(IsValid))]
    private bool _zeroPriceConfirmed;

    partial void OnPriceTextChanged(string value) => ZeroPriceConfirmed = false;

    /// <summary>Fiyat okunuyor ve 0 TL: onay kutusu görünür.</summary>
    public bool IsZeroPrice => PriceInput.Parse(PriceText) is { IsOk: true, Value: 0m };

    /// <summary>Satır neden gönderilemiyor; gönderilebiliyorsa null.</summary>
    public string? Problem
    {
        get
        {
            if (HasAxis && Variants.Count == 0) return "Bu ürünün satılabilir bedeni yok.";
            if (HasAxis && SelectedVariant is null) return $"{AxisName} seç.";
            var price = PriceInput.Parse(PriceText);
            return price.Status switch
            {
                PriceInputStatus.Empty => "Fiyat gir.",
                PriceInputStatus.Negative => "Fiyat eksi olamaz.",
                PriceInputStatus.Invalid => "Fiyat okunamadı (ör. 250 ya da 249,90).",
                _ => price.Value == 0m && !ZeroPriceConfirmed ? "0 TL için onay ver." : null,
            };
        }
    }

    public bool IsValid => Problem is null;

    /// <summary>Yönlendiricinin satırı. Yalnız <see cref="IsValid"/> satır için çağrılır.</summary>
    internal SalesOffBroadcastSaleLine ToRequestLine()
    {
        var price = PriceInput.Parse(PriceText).Value;
        return new SalesOffBroadcastSaleLine(ProductId, HasAxis ? SelectedVariant!.Id : null, price,
            price == 0m && ZeroPriceConfirmed);
    }

    private static string VariantText(CatalogVariant v) =>
        string.Join(" / ", new[] { v.Axis1Value, v.Axis2Value }.Where(x => !string.IsNullOrWhiteSpace(x)));
}
