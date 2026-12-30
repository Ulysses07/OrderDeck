using System;
using System.Collections.ObjectModel;
using System.Data.Common;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using OrderDeck.App.Services;
using OrderDeck.Core.Catalog;

namespace OrderDeck.App.ViewModels;

/// <summary>
/// Sağ paneldeki ürün kartı. Kaynağı replikanın üstündeki
/// <see cref="BroadcastCodeResolver"/>; yazma yolu YOK. Kod kutusu bir
/// <b>yayın kodu</b> kutusudur: operatörün yazdığı kod hem ürünü hem satıcı
/// ekseninin değerini birlikte belirler, kart da ikisini birlikte gösterir.
///
/// Neden salt okunur: katalogun tek sahibi panel. Operatör burada ürün
/// tanımlayabilseydi aynı ürünün iki ayrı gerçeği olurdu (yerelde tanımlı,
/// sunucuda yok) ve stok hareketi hangi ürüne yazılacağı belirsizleşirdi.
///
/// Üç durum: kod yok (boş kart) · kod çözülemedi
/// (<see cref="IsUnknown"/>) · kod çözüldü (<see cref="HasProduct"/>).
/// Bilinmeyen kod bir <b>hata değil</b>: operatör kodu yazarken her ara tuş
/// vuruşu tanınmayan bir koddur, akış kesilmez. Çözülemeyen kodun iletisi
/// <see cref="UnknownTitle"/> ve <see cref="UnknownHint"/>: metin katalogda
/// yoksa "katalogda yok", tanınan barkodun hedefi kodsuzsa "yayın kodu yok".
/// </summary>
public sealed partial class ProductCardViewModel : ObservableObject
{
    private readonly BroadcastCodeResolver _resolver;
    private readonly CatalogPhotoCache _photos;
    private readonly StockBalanceProvider _stock;
    private readonly ILogger<ProductCardViewModel>? _log;
    private ProductStockSnapshot? _lastStock;

    [ObservableProperty]
    private bool _stockRefreshFailed;

    /// <summary>
    /// Kartı yaratan iş parçacığının dispatcher'ı — üretimde UI thread'i
    /// (<c>MainShellViewModel</c> aynı kalıbı kullanıyor ve bu kartı kendi
    /// bağımlılığı olarak orada örnekletiyor). Fotoğraf haberi senkronun arka
    /// plan iş parçacığından geldiği için bağ güncellemesi buraya taşınmalı.
    /// </summary>
    private readonly Dispatcher _dispatcher;

    public ProductCardViewModel(
        BroadcastCodeResolver resolver, CatalogPhotoCache photos, StockBalanceProvider stock,
        ILogger<ProductCardViewModel>? log = null)
    {
        _log = log;
        _resolver = resolver;
        _photos = photos;
        _stock = stock;
        _dispatcher = Dispatcher.CurrentDispatcher;

        // Abonelikten ÇIKILMIYOR: hepsi DI'da singleton (AppHost:
        // CatalogPhotoCache, StockBalanceProvider ve ProductCardViewModel) ve
        // kart uygulama boyunca yaşıyor, yani sızacak bir şey yok. Kart bir gün
        // transient olursa bu satırlar IDisposable ister.
        _photos.PhotoCached += OnPhotoCached;
        _stock.BalancesChanged += OnBalancesChanged;
    }

    /// <summary>
    /// Yerel satış veya eşitleme bakiyeyi değiştirdi. Olay arka plandan da gelebilir.
    /// <see cref="RefreshBalances"/> gözlemlenen koleksiyonun elemanlarına
    /// yazdığı için UI iş parçacığına geçmek ŞART (fotoğraf yolundaki gibi
    /// InvokeAsync — senkron turu UI'yı beklemesin).
    /// </summary>
    private void OnBalancesChanged(object? sender, EventArgs e)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.InvokeAsync(RefreshAfterCommit);
            return;
        }

        RefreshAfterCommit();
    }

    private void RefreshAfterCommit()
    {
        // Etiket artık kalıcı. Kartın okuma hatası yazana geri dönüp
        // "sipariş yazılmadı" uyarısına ve mükerrer satışa yol açmamalı.
        try
        {
            RefreshBalances();
        }
        catch (DbException ex)
        {
            _log?.LogWarning(ex, "Kartın stok bakiyesi yenilenemedi");
            StockRefreshFailed = true;
            if (_lastStock is null) return;
            try { ShowStock(_stock.RefreshPending(_lastStock)); }
            catch (DbException readError)
            {
                _log?.LogWarning(readError, "Kartın bekleyen satışları da okunamadı");
            }
        }
    }

    /// <summary>
    /// Senkron bir fotoğrafı diske yerleştirdi. Kartın gösterdiği ürünün
    /// fotoğrafıysa yalnız <see cref="PhotoAbsolutePath"/> için haber ver.
    ///
    /// Karşılaştırma dispatcher'a geçmeden ÖNCE, çağıran iş parçacığında:
    /// soğuk önbellekte ilk tur bütün katalogu indiriyor, yüzlerce anahtarın
    /// hepsini UI kuyruğuna atmak yayın sırasında kuyruğu bedavaya şişirirdi.
    /// Bedeli, <c>CoverPhotoKey</c>'i UI thread'inin dışından okumak: değer bir
    /// dize referansı, yarım okunamaz; sonucun bayat olması da zararsız —
    /// kaçırılan haber bir sonraki <see cref="Load"/>'da zaten telafi olur,
    /// fazladan gelen haber ise yalnız getter'ı yeniden hesaplatır.
    /// </summary>
    private void OnPhotoCached(object? sender, string objectKey)
    {
        // Ordinal: önbellek dosya adı anahtarın SHA-256'sı, yani harf farkı
        // BAŞKA bir dosya demek. Harf duyarsız karşılaştırmak, karta ait
        // olmayan bir dosya için haber verirdi.
        if (!string.Equals(objectKey, CoverPhotoKey, StringComparison.Ordinal)) return;

        // InvokeAsync (Invoke değil): senkron turu UI'yı beklemeden devam
        // etsin, kilitlenecek bir yol da kalmasın.
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.InvokeAsync(RaisePhotoPathChanged);
            return;
        }

        RaisePhotoPathChanged();
    }

    // Yalnız fotoğraf yolu: Variants'a ya da başka bir koleksiyona dokunmak,
    // yayın ortasında kartı gereksiz yere yeniden kurardı.
    private void RaisePhotoPathChanged() => OnPropertyChanged(nameof(PhotoAbsolutePath));

    public ObservableCollection<CatalogVariantViewModel> Variants { get; } = new();
    public bool HasVisibleVariants => Variants.Count > 0;

    private static readonly System.Globalization.CultureInfo TrCulture =
        System.Globalization.CultureInfo.GetCultureInfo("tr-TR");

    // IsUnknown ve UnknownTitle Code'u okuyor: doğrudan bir Code ataması haber
    // vermeseydi "katalogda yok" bloğunun görünürlüğü ve ilk satırı bayat kalırdı.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnknown))]
    [NotifyPropertyChangedFor(nameof(UnknownTitle))]
    private string _code = string.Empty;

    [ObservableProperty]
    private string _name = string.Empty;

    // Alan DEĞİL, hesaplanan: iki bayrak da tek gerçekten (_resolution)
    // türüyor, birbirinden ya da çözümlemeden ayrışmaları imkânsız.
    public bool HasProduct => _resolution is not null;
    public bool IsUnknown => Code.Length > 0 && _resolution is null;

    /// <summary>
    /// "Katalogda yok" bloğunun ilk satırı. Tanınan barkodun hedefi kodsuzsa
    /// (<see cref="CatalogSaleTarget.Uncoded"/>) "yayın kodu yok" der, satıcı
    /// ekseni değeri varsa onu da adlandırır (tasarım 2026-12-28-urun-barkodu
    /// §5.8); metin hiç tanınmadıysa ya da pasif beden barkoduysa bugünkü
    /// "katalogda yok" kalır.
    /// </summary>
    public string UnknownTitle => SaleTarget.Uncoded switch
    {
        null => $"{Code} katalogda yok",
        { SellerAxisValue: var value } when string.IsNullOrWhiteSpace(value) => $"{Code}: bu ürünün yayın kodu yok",
        { SellerAxisValue: var value } => $"{Code}: {value!.Trim()} için yayın kodu yok",
    };

    /// <summary>"Katalogda yok" bloğunun ikinci satırı: operatöre panelde ne yapacağını söyler.</summary>
    public string UnknownHint => SaleTarget.Uncoded is null ? "Ürünü panelden ekleyin" : "Panelden yayın kodu verin";

    /// <summary>Katalogdaki satış fiyatı ("250,00 TL"); ürün yoksa ya da katalogda fiyat girilmemişse
    /// boş. Kod değişince FİYAT kutusu bununla dolar (K8) — kartta da görünür ki operatör kutudakinin
    /// nereden geldiğini görsün.</summary>
    [ObservableProperty]
    private string _catalogPriceText = string.Empty;

    /// <summary>Kartta ürün adının ardına eklenen " · Siyah" son eki; yoksa boş.</summary>
    [ObservableProperty]
    private string _sellerAxisSuffix = string.Empty;

    /// <summary>Çözülmüş kod; sipariş akışı bunu kart üzerinden okur.</summary>
    public BroadcastCodeResolution? Resolution => _resolution;
    internal CatalogSaleTarget SaleTarget { get; private set; } = CatalogSaleTarget.Empty;
    private BroadcastCodeResolution? _resolution => SaleTarget.Resolution;

    /// <summary>R2 nesne anahtarı; dosya yolu değil.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PhotoAbsolutePath))]
    private string? _coverPhotoKey;

    /// <summary>
    /// Önbellekte dosya yoksa <c>null</c> — Image bağı boş kalır, kart
    /// bozulmaz. Senkron o fotoğrafı indirdiği anda
    /// <see cref="CatalogPhotoCache.PhotoCached"/> haberi geliyor ve kart
    /// yalnız bu özellik için değişiklik duyurusu yapıyor
    /// (<see cref="OnPhotoCached"/>): kutu KENDİLİĞİNDEN dolar, operatörün
    /// başka bir koda gidip geri dönmesi gerekmez. Yeniden <see cref="Load"/>
    /// beklemek yetmezdi — <c>MainShellViewModel</c> Load'u yalnız aktif kod
    /// DEĞİŞİNCE çağırıyor.
    /// </summary>
    public string? PhotoAbsolutePath => _photos.ResolveAbsolute(CoverPhotoKey);

    private bool IsAxisless => _resolution is { HasAnyAxis: false };
    public string ProductLevelLabel => IsAxisless ? "Stok:" : "Varyantsız:";
    public bool IsAxislessStockNegative => IsAxisless && ProductLevelQuantity < 0;

    /// <summary>Eksensiz üründe toplam stok, eksenli üründe varyanta bağlanmamış bakiye.</summary>
    public int ProductLevelQuantity
    {
        get => _productLevelQuantity;
        private set
        {
            if (_productLevelQuantity == value) return;
            _productLevelQuantity = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasProductLevelQuantity));
            OnPropertyChanged(nameof(IsAxislessStockNegative));
        }
    }
    private int _productLevelQuantity;

    public bool HasProductLevelQuantity => HasProduct && (!HasVisibleVariants || ProductLevelQuantity != 0);

    /// <summary>
    /// Rozetlerdeki sayıları YERİNDE tazeler; koleksiyonu yeniden kurmaz.
    /// Yeniden kurmak yayın ortasında rozetlerin görsel olarak zıplamasına ve
    /// kaydırma konumunun kaybolmasına yol açardı.
    ///
    /// <para>Ürün yoksa sessizce çıkar — kod kutusu boşken ya da kod
    /// çözülemezken tazelenecek bir şey yok.</para>
    /// </summary>
    public void RefreshBalances()
    {
        if (_resolution is null)
        {
            ProductLevelQuantity = 0;
            StockRefreshFailed = false;
            return;
        }

        _lastStock = _stock.ForProduct(_resolution.Product.Id);
        ShowStock(_lastStock);
        StockRefreshFailed = false;
    }

    private void ShowStock(ProductStockSnapshot snapshot)
    {
        if (_resolution is null) return;
        foreach (var chip in Variants)
            chip.Quantity = snapshot.For(chip.VariantId);

        ProductLevelQuantity = _resolution.HasAnyAxis ? snapshot.ProductLevel : snapshot.Total;
    }

    /// <summary>
    /// Kod kutusundaki metni <b>yayın kodu</b> olarak çözer. Stok kodu burada
    /// bilerek aranmaz: stok kodu depo/raf dilidir, yayın kodu yayın dilidir;
    /// ikisini aynı kutuda kabul etmek "SK00001" yazan operatöre yanlış ürünü
    /// açabilirdi.
    /// </summary>
    public void Load(string? code)
    {
        var trimmed = (code ?? string.Empty).Trim();

        _lastStock = null;
        SaleTarget = _resolver.Capture(trimmed);

        // Kod çözüldüyse kartta KATALOĞUN yazımı durur ("ates" yazana "Ateş"
        // gösterilir), çözülmediyse operatörün yazdığı ham metin. Kanonik hâli
        // göstermek onayın kendisi: operatör kodun tanındığını yazımdan anlar,
        // ekrandan okuyup panele/kargo formuna geçirdiğinde de doğru olan gider.
        Code = _resolution?.Code ?? trimmed;

        if (_resolution is null)
        {
            Name = string.Empty;
            SellerAxisSuffix = string.Empty;
            CatalogPriceText = string.Empty;
            CoverPhotoKey = null;
            Variants.Clear();
        }
        else
        {
            Name = _resolution.Product.Name;
            SellerAxisSuffix = string.IsNullOrWhiteSpace(_resolution.SellerAxisValue)
                ? string.Empty
                : $" · {_resolution.SellerAxisValue!.Trim()}";
            CoverPhotoKey = _resolution.Product.CoverPhotoKey;
            CatalogPriceText = _resolution.Product.DefaultPrice > 0m
                ? _resolution.Product.DefaultPrice.ToString("N2", TrCulture) + " TL"
                : string.Empty;

            Variants.Clear();
            // Eksensiz ürünün otomatik varyantı barkod ve baskı için çözümde kalır.
            if (_resolution.HasAnyAxis)
            {
                foreach (var v in _resolution.Variants)
                    Variants.Add(new CatalogVariantViewModel(v, _resolution.Product.Code));
            }
        }

        RefreshBalances();

        OnPropertyChanged(nameof(HasProduct));
        OnPropertyChanged(nameof(IsUnknown));
        // Code aynı kalsa da sebep değişebilir: aynı ham metin bir katalog
        // turundan sonra "katalogda yok"tan "yayın kodu yok"a geçer.
        OnPropertyChanged(nameof(UnknownTitle));
        OnPropertyChanged(nameof(UnknownHint));
        OnPropertyChanged(nameof(HasVisibleVariants));
        OnPropertyChanged(nameof(ProductLevelLabel));
        OnPropertyChanged(nameof(HasProductLevelQuantity));
        OnPropertyChanged(nameof(IsAxislessStockNegative));
    }
}
