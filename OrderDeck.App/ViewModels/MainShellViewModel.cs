using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OrderDeck.App.Services;
using OrderDeck.App.Services.IntakeForm;
using OrderDeck.App.Views;
using OrderDeck.Chat.Bridge;
using OrderDeck.Chat.Facebook;
using OrderDeck.Chat.YouTube;
using OrderDeck.Core.Catalog;
using OrderDeck.Core.Chat;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Core.Time;
using OrderDeck.Labeling;
using OrderDeck.Licensing;
using OrderDeck.Licensing.Services;
using OrderDeck.Core.Settings;
using OrderDeck.Shared.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace OrderDeck.App.ViewModels;

public sealed partial class MainShellViewModel : ViewModelBase, IDisposable
{
    private readonly LabelService _labels;
    private readonly StreamSessionService _sessions;
    private readonly ILabelPrinter _printer;
    private readonly CustomerService _customers;
    private readonly CustomerRepository _customerRepo;
    private readonly LabelRepository _labelRepo;
    private readonly IClock _clock;
    private readonly GiveawayService _giveaways;
    private readonly Dispatcher _dispatcher;
    private readonly IDisposable _busSubscription;
    private readonly LicenseService _licenseService;
    private readonly IntakeFormSyncService _intakeSync;
    private readonly SettingsStore _settingsStore;

    /// <summary>
    /// Operatöre gösterilen uyarı/onay kutuları. Doğrudan
    /// <c>MessageBox.Show</c> ÇAĞIRMA: modal kutu testte gerçekten açılıp
    /// koşuyu kilitliyor ve kendi mesaj döngüsünde alakasız dispatcher
    /// işlerini pompalayarak rastgele hatalar üretiyordu.
    /// </summary>
    private readonly IDialogService _dialogs;

    /// <summary>
    /// Çekmece yığını (spec §6). Opsiyonel: kabuk ViewModel'i testlerde
    /// çekmecesiz kuruluyor ve çekmece açan tek akış (çekiliş) orada
    /// koşmuyor. Üretimde DI her zaman doldurur.
    /// </summary>
    private readonly Services.Drawers.IDrawerService? _drawers;
    private readonly Func<GelenOdemelerViewModel>? _gelenOdemelerFactory;

    /// <summary>
    /// Sayfa yığını (spec §6.1). Çekmece gibi opsiyonel ve aynı gerekçeyle:
    /// kabuk ViewModel'i testlerde sayfasız kuruluyor. Üretimde DI her zaman
    /// doldurur.
    /// </summary>
    private readonly Services.Pages.IPageService? _pages;

    /// <summary>Sol nav'ın vurgu için bağlandığı yığın
    /// (<c>{Binding Pages.CurrentKey}</c>). ViewModel'de aynalanmıyor —
    /// yığın zaten INotifyPropertyChanged yayınlıyor.</summary>
    public Services.Pages.IPageService? Pages => _pages;

    private readonly AnimationCatalogClient? _animationCatalogClient;
    private readonly ExtensionBridgeServer? _bridge;
    private readonly ViewerCountTracker? _viewers;

    /// <summary>
    /// Senkron durum satırı (Faz 0, D3). Opsiyonel: kabuk ViewModel'i testlerde
    /// senkronsuz kuruluyor; üretimde DI ikisini de doldurur (kayıtları D1'in
    /// DI testi sınıyor — eksik kayıt satırı sessizce kapatırdı).
    /// </summary>
    private readonly Services.Sync.SyncStatusTracker? _syncStatus;
    private readonly Func<int>? _pendingCount;
    private readonly Func<SyncAttention>? _attention;
    private readonly ILogger<MainShellViewModel> _log;

    /// <summary>Müşteri akışı — yalnız destek eylemi (D5b) için. Opsiyonel, aynı gerekçeyle; üretimde
    /// DI doldurur (<c>CustomerSyncDiTests</c> kaydı sınar).</summary>
    private readonly Services.Sync.CustomerChangesPullService? _customerPull;
    private readonly Services.Sync.CatalogSyncService? _catalogSync;
    private readonly BroadcastCodeResolver? _codeResolver;

    // 500 messages = ~30 seconds of scroll-back at the projected 30 msg/sec
    // peak across IG + TT + FB + YT, ~70 seconds at the realistic 7 msg/sec
    // average. Matches the ChatBus ring buffer cap so the UI never lags
    // behind the bus's history; WPF's VirtualizingStackPanel keeps render
    // cost flat at this size.
    private const int MaxChatMessages = 500;

    public ObservableCollection<ChatMessageViewModel> ChatMessages { get; } = new();

    /// <summary>
    /// Sohbet listesinin bağlandığı görünüm. Ayrı bir "filtrelenmiş
    /// koleksiyon" tutmuyoruz — ekleme/kırpma mantığı ChatMessages'ta
    /// olduğu gibi kalsın, filtre yalnız sunum katmanında olsun diye.
    /// </summary>
    public ICollectionView ChatView { get; }

    public ObservableCollection<LabelViewModel>       PrintQueue   { get; } = new();

    /// <summary>Multi-select kuyrukta seçili etiketler. Code-behind QueueList.SelectionChanged
    /// event'inden senkronize eder. Boş = hiç seçim yok.</summary>
    public ObservableCollection<LabelViewModel>       SelectedQueueItems { get; } = new();

    /// <summary>Yazdır butonu için dinamik label.</summary>
    public string PrintButtonLabel => SelectedQueueItems.Count > 0
        ? $"Yazdır ({SelectedQueueItems.Count})"
        : "Yazdır";

    /// <summary>Sil butonu için dinamik label.</summary>
    public string DeleteButtonLabel => SelectedQueueItems.Count switch
    {
        0 => "Seçileni Sil",
        1 => "Seçileni Sil",
        _ => $"Seçilenleri Sil ({SelectedQueueItems.Count})"
    };

    public GiveawayBannerViewModel Banner { get; }

    [ObservableProperty] private string _activeCode = "";

    /// <summary>Sağ paneldeki ürün kartı. Kod ya da katalog değişince yüklenir.</summary>
    public ProductCardViewModel ProductCard { get; }

    /// <summary>
    /// Kabuğun geri kalanına akan kod. <see cref="ActiveCode"/> kutunun HAM
    /// metni — kutuya barkod da okutulabiliyor (bkz. <c>BroadcastCodeResolver</c>),
    /// oysa aşağıdaki her şey yayın kodu üzerine kurulu: izleyici yoruma o kodu
    /// yazıyor, sipariş satırı onu taşıyor, müşteri etiketine o basılıyor.
    ///
    /// <para><b>Barkod aşağı sızsaydı</b> üç şey birden bozulurdu ve üçü de
    /// yayının ortasında, en pahalı anda görünürdü: "yalnız aktif kod" süzgeci
    /// 10 haneli sayıyı arayıp sohbeti bomboş bırakır, sipariş satırına
    /// okunaksız bir sayı yazılır, ürün sayacı okutmadan önce yazılmış
    /// siparişleri saymaz ve sıfırlanmış görünürdü. Barkodun işi kartı
    /// açmakla biter.</para>
    ///
    /// <para>Kart <c>Code</c>'u kanonik yazımıyla tutuyor ("ates" → "Ateş") ve
    /// çözülemeyen metinde kutudaki hâline düşüyor — yani senkronlanmamış bir
    /// kodu operatör yine de takip edebiliyor. Tek kaynak orası olsun diye
    /// kartı okuyoruz, aynı mantığı burada ikinci kez kurmuyoruz.</para>
    /// </summary>
    private string? EffectiveCode =>
        string.IsNullOrWhiteSpace(ProductCard.Code) ? null : ProductCard.Code;

    /// <summary>
    /// Kenar çubuğu alt bilgisindeki bağlantı noktaları. Sabit dört satır —
    /// eksik platform "bağlı değil" olarak görünür, listeden düşmez.
    /// </summary>
    public ObservableCollection<PlatformConnectionViewModel> Connections { get; } =
        new(new[]
        {
            new PlatformConnectionViewModel("youtube"),
            new PlatformConnectionViewModel("instagram"),
            new PlatformConnectionViewModel("tiktok"),
            new PlatformConnectionViewModel("facebook"),
        });

    [ObservableProperty] private string _printerStatusText = "Yazıcı seçilmedi";
    [ObservableProperty] private bool _isPrinterConfigured;

    /// <summary>Senkron durum satırı (D3): diğer bilgisayarlara yetişildi mi, gönderilmemiş
    /// kayıt var mı. Sağlıksızsa sarı; ipucu kırpılan metnin tamamı + sağlıksız durumda ve kalıcı
    /// uyarıda ne yapılacağı.</summary>
    [ObservableProperty] private string _syncStatusText = "";
    [ObservableProperty] private bool _isSyncHealthy = true;
    [ObservableProperty] private string _syncStatusTooltip = "";

    /// <summary>Durum satırı en çok bu aralıkla tazelenir — kaç çağıran tetiklerse tetiklesin.</summary>
    private const long SyncRefreshIntervalMs = 5_000;
    private long? _lastSyncRefreshAt;
    private bool _syncReadFailing;

    /// <summary>Durum satırı kapısının milisaniye saati (test dikişi; varsayılan
    /// <see cref="Environment.TickCount64"/> — duvar saati değişimlerinden etkilenmez).</summary>
    internal Func<long> SyncTicks { get; set; } = () => Environment.TickCount64;

    /// <summary>
    /// Yeni veri katmanı YOK: ViewerCountTracker zaten platform başına
    /// yapılandırılmış kayıt tutuyor, taze kayıt = bağlı.
    /// Instagram sağlık izleyicisi verildiyse Instagram satırı "en az bir hesap canlı" bilgisini son nabzın
    /// değerlendirmesinden okur (burada değerlendirme koşmaz) ve sayı göstermez (§8.6.4).
    /// Sohbet kaynağı izleyicisi verildiyse YouTube, Facebook ve TikTok satırlarının yeşili de son
    /// değerlendirmeden okunur (sohbet şeridiyle çelişmesin; Facebook böylece yeşil olabilir); izleyici sayısı
    /// yalnız bağlı ve kaydı olan platformda gösterilir.
    /// </summary>
    public void RefreshConnections()
    {
        var snap = _viewers?.GetSnapshot(TimeSpan.FromSeconds(90));
        foreach (var c in Connections)
        {
            var row = snap?.PerPlatform
                .FirstOrDefault(p => string.Equals(p.Platform, c.Platform, StringComparison.OrdinalIgnoreCase));
            c.ViewerCount = row?.Count ?? 0;
            if (_instagramHealth is not null && c.Platform == "instagram")
            {
                c.IsConnected = _instagramView?.AnyAccountLive ?? false;
                c.ShowViewerCount = false;
            }
            else if (_chatSources is not null && c.Platform != "instagram")
            {
                c.IsConnected = IsChatSourceLive(c.Platform);
                c.ShowViewerCount = c.IsConnected && row is not null;
            }
            else
            {
                c.IsConnected = row is not null;
                c.ShowViewerCount = c.IsConnected;
            }
        }
    }

    /// <summary>
    /// Yazıcı satırı. Yazıcının GERÇEKTEN hazır olup olmadığını sormuyoruz —
    /// spooler sorgusu ayrı bir iş; burada yalnız "seçilmiş mi" var.
    /// </summary>
    public void RefreshPrinterStatus(string? printerName)
    {
        IsPrinterConfigured = !string.IsNullOrWhiteSpace(printerName);
        PrinterStatusText = IsPrinterConfigured ? printerName!.Trim() : "Yazıcı seçilmedi";
    }

    /// <summary>
    /// Duyarlı yerleşim. Mockup'ın 1360px kırılımı: altında kenar çubuğu
    /// ikon moduna düşer. Pencere boyutunu view bildirir (SizeChanged).
    /// </summary>
    [ObservableProperty] private bool _isCompact;

    /// <summary>Mockup'ın 850px yükseklik kırılımı: ürün fotoğrafı kısalır.</summary>
    [ObservableProperty] private bool _isShort;

    [ObservableProperty] private int _productOrderCount;
    [ObservableProperty] private int _sessionLabelCount;
    [ObservableProperty] private int _queueCount;
    [ObservableProperty] private string _streamDurationText = "";
    [ObservableProperty] private string _clockText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SessionRevenueText))]
    private decimal _sessionRevenue;

    /// <summary>
    /// Ciro maskesi. Operatör yayında ekranını paylaşabiliyor; ciro
    /// izleyiciye görünmemeli. Yalnız görüntüyü değiştirir — SessionRevenue
    /// gerçek değeri tutmaya devam eder.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SessionRevenueText))]
    private bool _isRevenueMasked;

    public string SessionRevenueText => IsRevenueMasked
        ? "₺ ••••"
        : SessionRevenue.ToString("C0", CultureInfo.GetCultureInfo("tr-TR"));

    [RelayCommand] private void ToggleRevenueMask() => IsRevenueMasked = !IsRevenueMasked;

    [ObservableProperty] private string _chatSearchText = "";
    [ObservableProperty] private bool _onlyActiveCode;

    partial void OnChatSearchTextChanged(string value) => ChatView.Refresh();
    partial void OnOnlyActiveCodeChanged(bool value) => ChatView.Refresh();

    private bool ChatFilter(object item)
    {
        if (item is not ChatMessageViewModel m) return false;

        // "Yalnız aktif kod" — kod boşken filtreyi uygulamıyoruz, yoksa
        // sohbet tamamen boşalır ve operatör panel bozuldu sanır.
        var code = EffectiveCode;
        if (OnlyActiveCode && code is not null &&
            m.Text?.Contains(code, StringComparison.OrdinalIgnoreCase) != true)
            return false;

        if (string.IsNullOrWhiteSpace(ChatSearchText)) return true;

        var q = ChatSearchText.Trim();
        if (m.Username?.Contains(q, StringComparison.OrdinalIgnoreCase) == true
            || m.Text?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
            return true;

        // Kanal kimlikli YouTube satırı: kullanıcı adı kanal kimliğidir, operatör satırda handle'ı görür ve onu
        // yazar — o satır handle ile de bulunur (baştaki "@" yok sayılır: handle "@"lı da "@"sız da durabilir).
        // Öbür bütün satırlarda arama eskisi gibi yalnız kullanıcı adına ve metne bakar.
        if (!CustomerIdentity.IsYouTubeChannelId(m.Platform, m.Username)) return false;
        var handle = q.TrimStart('@');
        return handle.Length > 0 && m.Handle.Contains(handle, StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand]
    private Task RefreshCatalogAsync(CancellationToken ct) =>
        _catalogSync?.SyncOnceAsync(ct) ?? Task.CompletedTask;

    private int _catalogRefreshQueued;

    private void OnCatalogReplaced(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _catalogRefreshQueued, 1) != 0) return;
        if (_dispatcher.CheckAccess()) RefreshQueuedCatalog();
        else _dispatcher.InvokeAsync(RefreshQueuedCatalog);
    }

    private void RefreshQueuedCatalog()
    {
        if (Interlocked.Exchange(ref _catalogRefreshQueued, 0) != 0) RefreshActiveProduct();
    }

    // Dispatcher yalnız görsel yüklemeleri birleştirir. A → B → A geçişi
    // SQLite'taki nesillerde kalır. Bu sayaç kutu ve yayın değişikliklerini de kapsar.
    private long _approvalGeneration;
    private readonly record struct SaleContext(string? SessionId, long Login, long License, long WriteGeneration);
    private SaleContext _approvalContext;
    private long _writeGeneration;
    private bool _refreshAfterPicker;
    private CatalogSaleApproval? _pickerApproval;

    private SaleContext CurrentContext(string? sessionId) => new(sessionId,
        _licenseService.GetAuthSnapshot().Generation, _licenseService.GetLicenseSelection().Generation, _writeGeneration);

    private void ObserveSession(string? sessionId)
    {
        var current = CurrentContext(sessionId);
        if (_approvalContext == current) return;
        _approvalContext = current;
        InvalidateApprovals();
    }

    private void InvalidateApprovals()
    {
        _approvalGeneration++;
        _zeroPriceConfirmed = false;
        DropZeroPricePending();
        ClosePendingCodePrice();
    }

    private bool ApprovalsMatch(CatalogSaleTarget before, CatalogSaleTarget now)
    {
        if (!before.Matches(now, [], _zeroPriceConfirmed || _pendingCodePrice is not null)) return false;
        if (_zeroPricePending.Any(p => !p.Approval.Matches(now, [], allOptions: true))) return false;
        return _pickerApproval is null
            || _pickerApproval.Matches(now, ActiveVariantPicker!.SelectedValues, _zeroPriceConfirmed);
    }

    // Onay, arka plan turunun bildirimini dispatcher'da geçebilir. Bekleyen işi burada
    // tüketirsek çekmecenin finally bloğundan sonra aynı kart ikinci kez yüklenmez.
    private bool ApprovalIsCurrent(long generation, CatalogSaleApproval approval,
        IReadOnlyList<string> selected, bool allOptions)
    {
        RefreshQueuedCatalog();
        if (_disposed || !CanWrite()) return false;
        ObserveSession(_sessions.GetActive()?.Id);
        if (_priceOwner.Context != _approvalContext)
        {
            ApplyCodePrice(resetIfMissing: true);
            return false;
        }
        if (generation != _approvalGeneration || approval.SessionId != _approvalContext.SessionId) return false;
        var now = _codeResolver?.Capture(ActiveCode) ?? ProductCard.SaleTarget;
        if (approval.Matches(now, selected, allOptions)) return true;
        RefreshActiveProduct();
        return false;
    }

    partial void OnActiveCodeChanged(string value) => RefreshActiveProduct(codeEdited: true);

    private void RefreshActiveProduct(bool codeEdited = false)
    {
        if (_disposed) return;
        ObserveSession(_sessions.GetActive()?.Id);
        if (_variantPickerOpen && !codeEdited)
        {
            _refreshAfterPicker = true;
            if (_codeResolver is not null && !ApprovalsMatch(ProductCard.SaleTarget, _codeResolver.Capture(ActiveCode)))
                InvalidateApprovals();
            return;
        }

        var previous = ProductCard.SaleTarget;
        var previousCode = EffectiveCode;
        ProductCard.Load(ActiveCode);
        var now = ProductCard.SaleTarget;
        _refreshAfterPicker = false;
        var sameCode = string.Equals(previousCode, EffectiveCode, StringComparison.OrdinalIgnoreCase);
        var invalidated = !ApprovalsMatch(previous, now);
        var resetQuestion = invalidated && _pendingCodePrice is not null;
        if (invalidated) InvalidateApprovals();

        // Kart bir tuş vuruşuyla, bekleyen katalog bildiriminden önce yüklenebilir.
        // Fiyatın neslini son kart yüklemesinden değil, kutuya uygulanan tutardan oku.
        var contextChanged = _priceOwner.Context != _approvalContext;
        var sameTarget = _priceOwner.Target.SamePriceTarget(now, includeCatalogPrice: false);
        var abandoned = _priceOwner.Source == PriceSource.Proposal && _pendingCodePrice is null;
        if (!sameCode || !sameTarget || contextChanged || abandoned || _priceUnavailable)
            ApplyCodePrice(resetIfMissing: !codeEdited || sameCode || contextChanged || abandoned);
        else if (!_priceOwner.Target.SamePriceTarget(now))
        {
            if (_priceOwner.Source == PriceSource.Manual)
                RememberPrice(PriceSource.Manual);
            else if (!codeEdited)
                ApplyCodePrice(resetIfMissing: true);
        }
        if (resetQuestion && !codeEdited && !_priceUnavailable)
            PriceError = "Katalog değişti. Fiyat düzeltmesi uygulanmadı. Fiyatı yeniden gir.";
        RefreshHeroStats();
        ChatView.Refresh();
    }

    // ─── FİYAT kutusu (K8 + sahip kararı F1/F2/F4, 2026-10-12) ──────────────
    // Yanlış fiyatlı etiketin kaynakları burada kapanıyor: kod değişince önceki ürünün fiyatı sessizce yeni
    // ürüne taşınıyordu, katalog fiyatı hiç kullanılmıyordu ve kutu "99,50"yi 9950 okuyordu (PriceInput).
    //
    // Mezat modeli SABİT fiyat ("açık artırma değil"): bir yayında bir kodun TEK fiyatı vardır ve kaynağı o
    // yayındaki o kodun (iptal edilmemiş) etiketleridir — RAM'de ayrı bir fiyat belleği YOK; uygulama yeniden
    // açılınca da aynı sonuç (veritabanından, LabelService.GetCodePrice). Kurallar:
    //   - Etkin kod değişir → kodun bu yayında etiketi varsa kutu o fiyatı gösterir ("bu yayındaki fiyatı");
    //     yoksa katalogda fiyat varsa onu ("katalog fiyatı"); o da yoksa kutu kalır, değer başka ürünün ise
    //     "önceki üründen kaldı" vurgulanır.
    //   - Aynı hedefte kodun yazımı değişirse ("A1 ", "a1", aynı ürünün barkodu) fiyat korunur.
    //     Katalog yenilenince elle girilen fiyat ve yayın fiyatı korunur. Hedef değişirse onay düşer.
    //   - Etiketi olan kodun fiyatı kutuda değiştirilir → satır içi şerit (F2): "A1 kodunun N etiketi 250,00 TL.
    //     Hepsi 200,00 TL olsun mu?". Tuş vuruşunda değil, TEK onayla uygulanır: "Evet" kodun bütün
    //     düzeltilebilir etiketlerini fiyat düzeltme paketiyle yeni fiyata geçirir; "Vazgeç" kutuyu kodun
    //     fiyatına döndürür. Şerit beklerken o kod için etiket YAZILMAZ; başka koda geçilirse şerit kapanır,
    //     değişiklik uygulanmaz.
    //   - Şerit YALNIZ operatör kutudaki fiyatı değiştirince açılır (sahip: yayında operatörün kendisi başlatmadığı
    //     hiçbir şey etiketlemeyi durdurmaz). İptal, yedek onayı, tazeleme, eski veriden kalan karışık fiyat şeridi
    //     açmaz: kodda kutudakinden farklı fiyatlı etiket varsa kutunun altında ENGELLEMEYEN bir ipucu yazar
    //     (CodePriceHint), etiket kutudaki fiyatla yazılmaya devam eder.
    //   - Açık şerit bayatlarsa (kodun değişecek etiketi kalmadı: hepsi iptal edildi, kargoya verildi ya da zaten
    //     yazılan fiyatta) kendiliğinden kapanır, o kod için yazım açılır; kutu operatörün yazdığı değeri korur.
    //     Başka hiçbir şey onu kapatmaz — kodun çoğunluk fiyatı yazılan fiyata dönse de operatör cevap verene
    //     kadar sorar.
    //   - Düzeltmeden sonra etkin kod düzeltilen kodsa kutu yeni fiyatı gösterir (F4).
    //   - Kutu "bu yayındaki fiyatı"yken kaynak elden gider (yayın biter/başlar, kodun etiketleri iptal edilir) →
    //     kutu DEĞİŞMEZ, kaynağı yeniden okunur: katalog fiyatıysa öyle söylenir, değilse kutu nedeniyle
    //     vurgulanır ("önceki yayından kaldı", "bu yayında artık etiketi yok").
    // Etiket her zaman kutuda GÖRÜNEN fiyatla yazılır; gizli bir değer yok.

    private const string SessionPriceSource = "bu yayındaki fiyatı";
    private const string CatalogPriceSource = "katalog fiyatı";

    private enum PriceSource { Empty, Manual, Proposal, Session, Catalog, Carried, PreviousSession }

    // F1'de kod harf harf değiştirilirken taşınan fiyatın ilk hedefini de sakla.
    // Aynı kod başka bir ürüne verildiyse ara tuşlar bu bilgiyi silmemeli.
    private sealed record PriceOwner(CatalogSaleTarget Target, SaleContext Context, PriceSource Source,
        CatalogSaleTarget? Origin = null)
    {
        public bool Matches(CatalogSaleTarget target, SaleContext context) =>
            Context == context && Target.SamePriceTarget(target);
    }
    private PriceOwner _priceOwner = new(CatalogSaleTarget.Empty, default, PriceSource.Empty);
    private bool _priceUnavailable;

    private void RememberPrice(PriceSource source, CatalogSaleTarget? origin = null)
    {
        _priceOwner = new(ProductCard.SaleTarget, _approvalContext, source, origin);
        PriceSourceText = source switch
        {
            PriceSource.Session => SessionPriceSource,
            PriceSource.Catalog => CatalogPriceSource,
            _ => null
        };
    }

    private CatalogSaleApproval CaptureApproval(string sessionId, string? comment = null)
    {
        var generation = _approvalGeneration;
        var target = ProductCard.SaleTarget;
        // LabelService bu koşulu son katalog ve yayın kontrolüyle aynı yazma
        // işleminde de sınar. Burada yeni bağlantı açılmaz.
        return new(sessionId, target, comment, () => !_disposed && CanWrite() && !_priceUnavailable
            && generation == _approvalGeneration && _priceOwner.Matches(target, CurrentContext(sessionId)),
            () => ProductCard.SaleTarget);
    }

    /// <summary>Kutu programla dolduruluyor (kodun fiyatı, katalog, düzeltme) — değişiklik operatörün
    /// düzenlemesi sayılmaz.</summary>
    private bool _settingPriceProgrammatically;

    /// <summary>"önceki üründen kaldı": kod değişti, kodun ne bu yayında etiketi ne katalogda fiyatı var,
    /// kutudaki fiyat başka ürün için girilmişti. Kutu vurgulanır; operatör fiyata dokununca, kod değişince ya da
    /// etiket yazılınca kalkar. Aynı vurgu kutu "bu yayındaki fiyatı" iken kaynak elden gidince de yanar
    /// (<see cref="ReconcilePriceSource"/>): yayın bitti ya da kodun etiketleri iptal edildi. Metni
    /// <see cref="PriceCarriedOverText"/>.</summary>
    [ObservableProperty] private bool _isPriceCarriedOver;

    private const string ProductCarryHint = "önceki üründen kaldı — bu ürünün fiyatı mı?";
    private const string StreamCarryHint = "önceki yayından kaldı — bu yayının fiyatı mı?";
    private const string NoLabelsLeftHint = "bu yayında artık etiketi yok — bu fiyat doğru mu?";

    /// <summary>Vurgunun metni (kutunun altında, sarı): neden kutudaki fiyattan şüphelenilmeli.</summary>
    [ObservableProperty] private string _priceCarriedOverText = ProductCarryHint;

    /// <summary>Kutudaki fiyatın kaynağı (kutunun altında): "bu yayındaki fiyatı" ya da "katalog fiyatı";
    /// null = operatörün yazdığı (ya da kaynağı yok).</summary>
    [ObservableProperty] private string? _priceSourceText;

    /// <summary>Kutunun altındaki satır içi hata (geçersiz/eksi fiyat). Pop-up değil.</summary>
    [ObservableProperty] private string? _priceError;

    /// <summary>0 TL onayı bekleyen yorumların satır içi sorusu; null = soru yok.</summary>
    [ObservableProperty] private string? _zeroPricePrompt;

    /// <summary>0 TL sorusu yanıtlanmadan fiyat ya da kod değişti ve bekleyen yorumlar YAZILMADI:
    /// adlarıyla söylenir (operatör yeniden tıklar). Yazılan yorum listeden düşer; null = yok.</summary>
    [ObservableProperty] private string? _zeroPriceDropped;

    /// <summary>0 TL sorusu açıkken tıklanan yorumlar, tıklama sırasıyla ("ilk yazan alır"): soru
    /// hepsini birlikte sorar, "Evet" hepsini bu sırayla yazar. Sonraki tıklama öncekini EZMEZ.</summary>
    private sealed record PendingComment(ChatMessageViewModel Message, long Generation, CatalogSaleApproval Approval);
    private readonly List<PendingComment> _zeroPricePending = new();

    /// <summary>Yazılmadan düşen yorumlar (<see cref="ZeroPriceDropped"/>).</summary>
    private readonly List<ChatMessageViewModel> _zeroPriceDroppedItems = new();

    /// <summary>Operatör bu kutu metni ve bu ürün için 0 TL'yi onayladı; metin ya da kod değişince
    /// düşer.</summary>
    private bool _zeroPriceConfirmed;

    /// <summary>Şeridin beklettiği fiyat değişikliği (F2): hangi yayında, hangi kod, hangi fiyat.</summary>
    private sealed record PendingCodePrice(long Generation, CodePriceApproval Approval, decimal NewPrice)
    {
        public string SessionId => Approval.Sale.SessionId;
        public string Code => Approval.Sale.Target.Code!;
    }

    private PendingCodePrice? _pendingCodePrice;

    /// <summary>F2 şeridinin sorusu ("A1 kodunun 18 etiketi 250,00 TL. Hepsi 200,00 TL olsun mu?");
    /// null = şerit kapalı.</summary>
    [ObservableProperty] private string? _codePriceQuestion;

    /// <summary>Şeridin "Evet"i uygulanamadı (ör. etiket yazıcıda): satır içi, şerit açık kalır.</summary>
    [ObservableProperty] private string? _codePriceError;

    /// <summary>Kutunun altında ENGELLEMEYEN ipucu: etkin kodun bu yayında kutudakinden farklı fiyatlı etiketleri
    /// var ve operatör fiyatı değiştirmedi (eski veriden kalan karışık fiyat, iptal ya da yedek onayı sonrası) —
    /// "A1 kodunda farklı fiyatlı 2 etiket var — …". Şerit gibi sormaz, yazımı durdurmaz; etiket kutudaki fiyatla
    /// yazılır. Şerit açıkken null (şerit zaten söylüyor).</summary>
    [ObservableProperty] private string? _codePriceHint;

    /// <summary>Şerit beklerken tıklanan, YAZILMAYAN yorumlar (adlarıyla — operatör onaydan sonra yeniden
    /// tıklar). Yazılan yorum listeden düşer; operatör "Tamam"la kapatır.</summary>
    [ObservableProperty] private string? _codePriceBlocked;

    private readonly List<ChatMessageViewModel> _codePriceBlockedItems = new();

    /// <summary>Şeritte "Evet" denilen düzeltmenin satır içi sonucu (yeniden baskı sorusu, düzeltilmiş istek
    /// listesi — çekmecedekiyle aynı görünüm); null = yok. "Kapat"la kalkar. Yerine başka bir (yayın, kod) sonucu
    /// geçerse ya da yayın değişirse cevaplanmamış işi "Basılanlar"daki kalıcı sonuç şeridine düşer
    /// (<see cref="RetireCodePriceCorrection"/>).</summary>
    [ObservableProperty] private PriceCorrectionViewModel? _codePriceCorrection;

    partial void OnActivePriceTextChanged(string value)
    {
        PriceError = null;
        _priceUnavailable = false;
        _approvalGeneration++;
        _zeroPriceConfirmed = false;
        if (PriceInput.Parse(value) is not { IsOk: true, Value: 0m })
        {
            DropZeroPricePending();
        }
        if (_settingPriceProgrammatically) return;
        // Operatörün düzenlemesi: kutudaki değer artık şimdiki kodun fiyatı (henüz etikete yazılmadı).
        ObserveSession(_sessions.GetActive()?.Id);
        RememberPrice(PriceSource.Manual);
        IsPriceCarriedOver = false;
        EvaluateCodePriceChange(operatorEdit: true);
    }

    /// <summary>Okuma hatasında yeni fiyatın kaynağı bilinmiyor. Kutu yeniden
    /// okunana veya operatör fiyat girene kadar satış bekler.</summary>
    private CodePrice? ActiveCodePrice(string? code, out string? sessionId)
    {
        sessionId = null;
        if (code is null) return null;
        try
        {
            sessionId = _sessions.GetActive()?.Id;
            if (sessionId is null) return null;
            return _labels.GetCodePrice(sessionId, code, ProductCard.SaleTarget);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Kodun bu yayındaki fiyatı okunamadı");
            InvalidateApprovals();
            ShowPrice("", PriceSource.Empty);
            _priceUnavailable = true;
            PriceError = "Yayın fiyatı okunamadı. Kataloğu yenile veya fiyatı yeniden gir.";
            CodePriceHint = null;
            return null;
        }
    }

    /// <summary>Etkin kod değişince (her tuşta): kodun bu yayındaki fiyatı, yoksa katalog fiyatı, o da yoksa kutu
    /// kalır ve değer başka ürünün ise vurgulanır (F1). Katalog açık kodu başka hedefe bağladıysa eski
    /// hedefin fiyatını taşımayız. Yeni fiyat yoksa 0 TL yeniden onay ister.</summary>
    private void ApplyCodePrice(bool resetIfMissing)
    {
        if (_priceUnavailable) PriceError = null;
        _priceUnavailable = false;
        var code = EffectiveCode;
        var catalogPrice = ProductCard.Resolution?.Product.DefaultPrice ?? 0m;
        var sessionPrice = ActiveCodePrice(code, out _);
        if (_priceUnavailable) return;
        var origin = _priceOwner.Origin ?? _priceOwner.Target;
        var sameOriginCode = string.Equals(origin.Code, code, StringComparison.OrdinalIgnoreCase);
        if (code is not null && sessionPrice is not null)
        {
            ShowPrice(PriceInput.Format(sessionPrice.Price), PriceSource.Session);
        }
        else if (code is not null && catalogPrice > 0m)
        {
            ShowPrice(PriceInput.Format(catalogPrice), PriceSource.Catalog);
        }
        else if (resetIfMissing || (sameOriginCode && !origin.SamePriceTarget(ProductCard.SaleTarget)))
        {
            ShowPrice("0", PriceSource.Empty);
        }
        else
        {
            var empty = _priceOwner.Source == PriceSource.Empty;
            var carried = !empty && code is not null && origin.Code is not null && !sameOriginCode
                && PriceInput.Parse(ActivePriceText).IsOk;
            // F1 uyarısı eski tutarı gösterebilir. Başka bir kod için elle
            // yazılan tutarı yeni hedefin fiyatı olarak kabul etme.
            if (_priceOwner.Source != PriceSource.Manual || origin.Code is null)
                RememberPrice(empty ? PriceSource.Empty : PriceSource.Carried, empty ? null : origin);
            if (carried) PriceCarriedOverText = ProductCarryHint;
            IsPriceCarriedOver = carried;
        }
        UpdateCodePriceHint(code, sessionPrice);
    }

    /// <summary>
    /// Kutu "bu yayındaki fiyatı" diyor ama kaynağı elden gitmiş olabilir — yayın bitti ya da başladı, kodun
    /// etiketleri iptal edildi, yedek başka fiyata onaylandı: kaynak yeniden okunur. Kutunun DEĞERİ değişmez (sessiz
    /// değişiklik yok); yalnız söylediği düzelir. Kodun bu yayında hâlâ etiketi varsa ve fiyatı kutudakinden
    /// başkaysa kutu artık kodun fiyatı değildir: kaynak kalkar, şerit AÇILMAZ — operatör fiyatı değiştirmedi;
    /// kutunun altındaki ipucu farklı fiyatlı etiketleri söyler (<see cref="UpdateCodePriceHint"/>), yazım kutudaki
    /// fiyatla sürer. Eskiden şerit kendiliğinden açılıyor ve yanıtlanana kadar o kod için etiket yazılmıyordu.
    /// Etiket kalmadıysa katalogla eşleşen fiyatın kaynağı güncellenir. Diğer tutarlar uyarıyla
    /// vurgulanır — eskiden kaynak "bu yayındaki fiyatı" kalıyor (iptal) ya da hiçbir şey söylenmiyordu (yeni
    /// yayın): aynı kod, operatörün koddan çıkıp dönmesine göre iki ayrı fiyat gösteriyordu.
    /// </summary>
    private void ReconcilePriceSource(bool streamChanged)
    {
        if (_priceOwner.Source != PriceSource.Session) return;
        var code = EffectiveCode;
        var parsed = PriceInput.Parse(ActivePriceText);
        if (code is null || !parsed.IsOk)
        {
            RememberPrice(PriceSource.Carried);
            return;
        }
        if (ActiveCodePrice(code, out _) is { } info)
        {
            if (parsed.Value != info.Price) RememberPrice(PriceSource.Carried);
            return;
        }
        if (_priceUnavailable) return;
        if (ProductCard.Resolution?.Product.DefaultPrice is > 0m and var catalog && parsed.Value == catalog)
        {
            RememberPrice(PriceSource.Catalog);
            return;
        }
        RememberPrice(streamChanged ? PriceSource.PreviousSession : PriceSource.Carried);
        PriceCarriedOverText = streamChanged ? StreamCarryHint : NoLabelsLeftHint;
        IsPriceCarriedOver = true;
    }

    /// <summary>Kutuyu programla doldurur ve kaynağı o anki satış hedefine bağlar.</summary>
    private void ShowPrice(string text, PriceSource source)
    {
        _settingPriceProgrammatically = true;
        try { ActivePriceText = text; }
        finally { _settingPriceProgrammatically = false; }
        RememberPrice(source);
        IsPriceCarriedOver = false;
    }

    /// <summary>Kutu etkin kodun bu yayındaki fiyatını gösterir (F2 "Vazgeç", F4 düzeltme sonrası); kodun etiketi
    /// yoksa kutuya dokunulmaz. Bekleyen fiyat değişikliği kapanır.</summary>
    private void ShowActiveCodePrice()
    {
        ClosePendingCodePrice();
        var code = EffectiveCode;
        var price = ActiveCodePrice(code, out _);
        if (price is not null)
            ShowPrice(PriceInput.Format(price.Price), PriceSource.Session);
        UpdateCodePriceHint(code, price);
    }

    /// <summary>
    /// F2 şeridinin TEK karar noktası. <paramref name="operatorEdit"/>: operatör kutudaki fiyatı değiştirdi — etkin
    /// kodun bu yayında düzeltilebilir etiketi varsa ve yazılan fiyat kodun fiyatından farklıysa şerit açılır (ya da
    /// metni güncellenir). Şerit YALNIZ böyle açılır. Operatörün düzenlemesi değilse (kodun etiketleri kutunun
    /// dışında değişti, ya da şeridin beklettiği yazım/onay anı) yalnız AÇIK şerit yeniden denetlenir: değişecek
    /// etiket kaldıkça (yazılan fiyattan farklı fiyatlı düzeltilebilir etiket) operatör cevap verene kadar açık
    /// kalır, metni güncellenir. Kodun çoğunluk fiyatı yazılan fiyata dönse de (ör. eski fiyatlı etiketlerin bir
    /// kısmı iptal edildi) kalır: operatörün başlattığı "Hepsi X olsun mu?" kendisi cevap vermeden düşüyor, eski
    /// fiyatlı etiketler eski fiyatta kalıyordu. Yalnız bayatsa kapanır ve o kod için yazım açılır: kodun
    /// değişecek etiketi kalmadı (hepsi iptal edildi, kargoya verildi ya da zaten yazılan fiyatta) ya da yayın
    /// değişti. Kutunun değeri hiçbir durumda değişmez. Uygulama YOK — yalnız soru.
    /// </summary>
    private void EvaluateCodePriceChange(bool operatorEdit)
    {
        if (operatorEdit) CodePriceError = null;
        var code = EffectiveCode;
        var parsed = PriceInput.Parse(ActivePriceText);
        var info = ActiveCodePrice(code, out var sessionId);
        var asks = info is { Correctable: > 0 } && sessionId is not null && parsed.IsOk
            && (operatorEdit
                ? parsed.Value != info.CorrectionPrice
                : info.Groups.Any(g => g.Price != parsed.Value));
        var mayAsk = operatorEdit
            || (_pendingCodePrice is { } open && string.Equals(open.SessionId, sessionId, StringComparison.Ordinal));
        if (asks && mayAsk)
        {
            RememberPrice(PriceSource.Proposal);
            var sale = CaptureApproval(sessionId!);
            _pendingCodePrice = new PendingCodePrice(_approvalGeneration, new CodePriceApproval(sale, info!), parsed.Value);
            CodePriceQuestion = CodePriceQuestionText(code!, info!, parsed.Value);
            UpdateCodePriceBlocked();
            CodePriceHint = null;
            return;
        }
        ClosePendingCodePrice();
        // Kodun fiyatına geri yazıldı: soracak bir şey yok.
        if (info is { Correctable: > 0 } && parsed.IsOk && parsed.Value == info.Price)
            RememberPrice(PriceSource.Session);
        else if (_priceOwner.Source == PriceSource.Proposal && _priceOwner.Context.SessionId == sessionId)
            RememberPrice(PriceSource.Manual);
        UpdateCodePriceHint(code, info);
    }

    /// <summary>Kodun etiketleri kutunun dışında değişti (iptal, yedek onayı): açık şerit yeniden denetlenir
    /// (bayatsa kapanır), ipucu tazelenir. Kapalı şerit AÇILMAZ — operatör fiyatı değiştirmedi.</summary>
    private void RecheckCodePrice()
    {
        if (_pendingCodePrice is not null)
        {
            EvaluateCodePriceChange(operatorEdit: false);
            return;
        }
        var code = EffectiveCode;
        UpdateCodePriceHint(code, ActiveCodePrice(code, out _));
    }

    /// <summary>
    /// <see cref="CodePriceHint"/>: kodun bu yayındaki düzeltilebilir etiketlerinden kutudaki fiyattan farklı
    /// olanların sayısı (eski veriden kalan karışık fiyat, iptal ya da başka fiyata onaylanmış yedek). Şerit açıkken
    /// yazılmaz (şerit söylüyor). Sormaz, yazımı durdurmaz — düzeltmek operatörün kararı: "Fiyatı düzelt" kodun
    /// bütün etiketlerini tek fiyata geçirir (F3).
    /// </summary>
    private void UpdateCodePriceHint(string? code, CodePrice? info)
    {
        var parsed = PriceInput.Parse(ActivePriceText);
        var differing = _pendingCodePrice is null && code is not null && info is not null && parsed.IsOk
            ? info.Groups.Where(g => g.Price != parsed.Value).Sum(g => g.Count)
            : 0;
        CodePriceHint = differing == 0
            ? null
            : $"{code} kodunda farklı fiyatlı {differing} etiket var — Basılanlar'dan ya da kuyruktan " +
              "\"Fiyatı düzelt\"le düzeltebilirsin.";
    }

    private static string CodePriceQuestionText(string code, CodePrice info, decimal newPrice)
    {
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        var now = info.IsMixed
            ? $"{code} kodunun {info.Correctable} etiketi: {CodeOption.PricesText(info.Groups)}."
            : $"{code} kodunun {info.Correctable} etiketi {info.Groups[0].Price.ToString("N2", tr)} TL.";
        var shipped = info.Shipped > 0 ? $" Kargoya verilmiş {info.Shipped} etiket değişmez." : "";
        return $"{now} Hepsi {newPrice.ToString("N2", tr)} TL olsun mu?{shipped}";
    }

    private void ClosePendingCodePrice()
    {
        if (_pendingCodePrice is null && CodePriceQuestion is null) return;
        _pendingCodePrice = null;
        CodePriceQuestion = null;
        CodePriceError = null;
        UpdateCodePriceBlocked();
    }

    /// <summary>Şeridin "Evet"i (F2): kodun bu yayındaki BÜTÜN düzeltilebilir etiketleri (kuyruk, basılmış,
    /// yedekler; iptal ve kargoya verilmiş dosyadakiler hariç) yeni fiyata — "Fiyatı düzelt"in paketiyle
    /// (toplamlar, açık kargo dosyası, senkron; uçuştaki baskı reddi). Sonuç (yeniden baskı sorusu, düzeltilmiş
    /// istek listesi) kutunun altında satır içi. Uygulanamazsa (ör. etiket yazıcıda) şerit açık kalır, sebep
    /// şeritte yazar. Şerit bayatsa (kodun düzeltilebilir etiketi kalmadı) hata vermeden kapanır.</summary>
    [RelayCommand(CanExecute = nameof(CanWrite))]
    private void ConfirmCodePrice()
    {
        if (_pendingCodePrice is not { } asked) return;
        if (!ApprovalIsCurrent(asked.Generation, asked.Approval.Sale, [], allOptions: true)
            || !string.Equals(EffectiveCode, asked.Code, StringComparison.OrdinalIgnoreCase))
        {
            // Yayın ya da kod değişti: soru artık geçerli değil.
            ClosePendingCodePrice();
            return;
        }
        // Soru sorulduktan sonra kodun etiketleri kabuğun görmediği bir yoldan değişmiş olabilir (ör. kargoya
        // verildi): şerit bayatsa kapanır — "Düzeltilecek etiket yok." deyip açık kalması o kodun yazımını
        // kilitliyordu.
        EvaluateCodePriceChange(operatorEdit: false);
        if (_pendingCodePrice is not { } pending) return;
        if (!asked.Approval.Shown.Covers(pending.Approval.Shown)) return;

        var vm = WireCorrection(PriceCorrectionViewModel.ForCode(
            _labels, _paymentFollowUp, pending.SessionId, pending.Code, DateTime.Now,
            inFlight: () => _printInFlightIds,
            applied: ApplyPriceCorrection,
            reprint: ReprintAsync,
            cloudApiEnabled: SafeCloudApiEnabled(), approval: pending.Approval));
        vm.NewPriceText = PriceInput.Format(pending.NewPrice);
        // Şeridin sorusu yeni fiyatı adıyla sordu: 0 TL için ikinci onay istenmez.
        if (pending.NewPrice == 0m) vm.IsZeroConfirmPending = true;
        vm.ConfirmCommand.Execute(null);
        if (!vm.IsDone)
        {
            if (!ApprovalIsCurrent(pending.Generation, pending.Approval.Sale, [], allOptions: true))
            {
                ClosePendingCodePrice();
                _dialogs.Show("Yayın veya ürün değişti. Fiyat yazılmadı. Fiyatı yeniden gir.",
                    "Fiyatı kontrol et", DialogSeverity.Warning);
                return;
            }
            EvaluateCodePriceChange(operatorEdit: false);
            CodePriceError = vm.BlockingMessage ?? vm.NewPriceError ?? "Fiyat değiştirilemedi.";
            return;
        }

        // Düzeltme uygulandı; kutu (F4, ApplyPriceCorrection) kodun yeni fiyatını gösteriyor.
        ClosePendingCodePrice();
        if (pending.NewPrice == 0m) _zeroPriceConfirmed = true;
        vm.Close = () =>
        {
            if (ReferenceEquals(CodePriceCorrection, vm)) CodePriceCorrection = null;
        };
        // Yuva tek: önceki sonuç operatör "Kapat" demeden yerini bu sonuca bırakıyor. Yalnız AYNI yayının AYNI
        // kodunun sonucuysa yeni sonuç aynı etiketler ve kişiler için soruyu ve listeyi güncel tutarlarla yeniden
        // kurar — ödenmişlerin "fark"ı etiketin ödendiği fiyata göredir (Label.PaidPrice, CorrectedPaymentRequests.Plan):
        // önceki sonucun farkı yenisinin içinde, 250 → 200 → 190'da −60 (bu düzeltmede −10). Değilse (başka kod ya da başka yayın — kodlar
        // her yayında yeniden kullanılıyor) cevaplanmamış işi kalıcı sonuç şeridine yazılır: iz bırakmadan ezilince
        // kâğıtlarda eski fiyat kalıyor, eski tutarla istenmiş kişiye düzeltilmiş istek hiç gitmiyordu.
        if (CodePriceCorrection is { } previous && !previous.Covers(pending.SessionId, pending.Code))
            RetireCodePriceCorrection(string.Equals(previous.SessionId, pending.SessionId, StringComparison.Ordinal)
                ? "sonuç kapatılmadan başka bir kodun fiyatı değiştirildi"
                : StreamChangedOutcomeReason);
        CodePriceCorrection = vm;
    }

    private const string StreamChangedOutcomeReason =
        "sonuç kapatılmadan yayın değişti — etiketler önceki yayında (Yayın Raporu → \"Basılan etiketler\")";

    /// <summary>FİYAT kutusunun altındaki satır içi sonucu kaldırır; cevaplanmamış işi (yanıtlanmamış yeniden baskı
    /// sorusu, gönderilmemiş düzeltilmiş istek, ödenmişlerin farkı) adlarıyla "Basılanlar"daki kalıcı sonuç şeridine
    /// yazılır, başlıkta okunmamış işareti yanar. Süren iş (yeniden baskı, gönderim) bitince sonucunu zaten oraya
    /// yazar (<see cref="WireCorrection"/>).</summary>
    private void RetireCodePriceCorrection(string reason)
    {
        if (CodePriceCorrection is not { } previous) return;
        CodePriceCorrection = null;
        if (previous.UnansweredWork(reason) is { } unanswered) AddPrintedOutcome(unanswered, needsAction: true);
    }

    /// <summary>Şeridin "Vazgeç"i (F2): değişiklik uygulanmaz, kutu kodun bu yayındaki fiyatına döner.</summary>
    [RelayCommand]
    private void CancelCodePrice()
    {
        if (_pendingCodePrice is null) return;
        ShowActiveCodePrice();
    }

    [RelayCommand]
    private void DismissCodePriceBlocked()
    {
        _codePriceBlockedItems.Clear();
        CodePriceBlocked = null;
    }

    private void UpdateCodePriceBlocked()
        => CodePriceBlocked = _codePriceBlockedItems.Count == 0
            ? null
            : _pendingCodePrice is not null
                ? $"Önce fiyat değişikliğini onayla — yazılmadı: {NameList(_codePriceBlockedItems)}"
                : $"Fiyat onayı beklerken yazılmadı: {NameList(_codePriceBlockedItems)} — gerekirse yeniden tıkla.";

    /// <summary>Yayın başladı ya da bitti: kodun fiyatı yayına özel. Bekleyen fiyat değişikliği eski yayının
    /// sorusuydu — kapanır; kutu olduğu gibi kalır (kutu sessizce değişmez) ama kaynağı artık "bu yayındaki
    /// fiyatı" değil: katalog fiyatıysa öyle söylenir, değilse "önceki yayından kaldı" diye vurgulanır — yeni
    /// yayının ilk yorumu dünkü fiyatla işaretsiz yazılmasın (<see cref="ReconcilePriceSource"/>). Kutunun altındaki
    /// satır içi sonuç önceki yayının: kaldırılır, cevaplanmamış işi kalıcı sonuç şeridine düşer — yeni yayında
    /// kuyruğun üstünde kalıp sonra başka bir sonuçla iz bırakmadan ezilmesin.</summary>
    private void ForgetStreamPrice()
    {
        ClosePendingCodePrice();
        RetireCodePriceCorrection(StreamChangedOutcomeReason);
        ReconcilePriceSource(streamChanged: true);
        if (_approvalContext.SessionId is not null)
        {
            // F1 yalnız önceki yayında gerçekten kullanılmış, işaretli fiyatı
            // taşıyabilir. Cevapsız düzeltme yeni yayının fiyatı olamaz.
            if (_priceOwner.Source == PriceSource.PreviousSession
                && _priceOwner.Context with { SessionId = _approvalContext.SessionId } == _approvalContext)
                RememberPrice(PriceSource.Carried);
            else
                ApplyCodePrice(resetIfMissing: true);
        }
        RecheckCodePrice();
    }

    /// <summary>Etiketler kabuğun bir yolundan iptal edildi (kuyruktan çıkarma, toplu iptal, müşteri detayı, yedek
    /// aktarımı): etkin kodun kaynağı yeniden okunur (<see cref="ReconcilePriceSource"/>), açık şerit yeniden
    /// denetlenir (bayatsa kapanır), ipucu tazelenir (<see cref="RecheckCodePrice"/>).</summary>
    private void AfterLabelsCancelled()
    {
        ReconcilePriceSource(streamChanged: false);
        RecheckCodePrice();
    }

    /// <summary>Düzeltme yazıldı (çekmece ya da şerit): etkin kod düzeltilen kodsa kutu kodun yeni fiyatını
    /// gösterir (F4) — kod veritabanından okunur, ayrı bellek yok. Başka yayının düzeltmesi (rapordan) kutuya
    /// dokunmaz.</summary>
    private void ShowCorrectedCodePrice(PriceCorrectionResult result)
    {
        var code = EffectiveCode;
        if (code is null) return;
        var sessionId = _sessions.GetActive()?.Id;
        if (result.Corrected.Any(c =>
                string.Equals(c.Before.SessionId, sessionId, StringComparison.Ordinal)
                && string.Equals(c.Before.Code?.Trim(), code, StringComparison.OrdinalIgnoreCase)))
            ShowActiveCodePrice();
    }

    /// <summary>0 TL sorusunun "Evet"i: bekleyen yorumlar tıklama sırasıyla 0 TL ile yazılır; aynı
    /// kutu metni ve aynı ürünle sonraki yorumlar yeniden sorulmaz.</summary>
    [RelayCommand]
    private async Task ConfirmZeroPriceAsync()
    {
        // Yalnız sıradaki yorumu al. Çekmece beklerken hedef değişirse kalanları
        // DropZeroPricePending operatöre adlarıyla gösterebilsin.
        while (_zeroPricePending.Count > 0)
        {
            var pending = _zeroPricePending[0];
            if (!ApprovalIsCurrent(pending.Generation, pending.Approval, [], allOptions: true))
            {
                DropZeroPricePending();
                return;
            }
            ZeroPricePrompt = null;
            _zeroPriceConfirmed = true;
            _zeroPricePending.RemoveAt(0);
            await AddChatToQueueAsync(pending.Message, pending);
        }
    }

    /// <summary>"Vazgeç": operatörün kararı — bekleyen yorumlar yazılmaz.</summary>
    [RelayCommand]
    private void CancelZeroPrice()
    {
        _zeroPricePending.Clear();
        ZeroPricePrompt = null;
    }

    [RelayCommand]
    private void DismissZeroPriceDropped()
    {
        _zeroPriceDroppedItems.Clear();
        ZeroPriceDropped = null;
    }

    /// <summary>Soru yanıtlanmadan fiyat ya da kod değişti: bekleyen yorumlar YAZILMAZ (soru 0 TL'yi ve
    /// tıklandığı ürünü soruyordu) ama sessizce de kaybolmaz — adlarıyla gösterilir.</summary>
    private void DropZeroPricePending()
    {
        if (_zeroPricePending.Count == 0) return;
        foreach (var pending in _zeroPricePending)
            if (!_zeroPriceDroppedItems.Contains(pending.Message)) _zeroPriceDroppedItems.Add(pending.Message);
        _zeroPricePending.Clear();
        ZeroPricePrompt = null;
        UpdateZeroPriceDropped();
    }

    private void UpdateZeroPriceDropped()
        => ZeroPriceDropped = _zeroPriceDroppedItems.Count == 0
            ? null
            : $"0 TL sorusu yanıtlanmadan fiyat/kod değişti; yazılmadı: {NameList(_zeroPriceDroppedItems)} — " +
              "gerekirse yeniden tıkla.";

    private static string NameList(IReadOnlyList<ChatMessageViewModel> messages)
    {
        const int Shown = 8;
        var names = string.Join(", ", messages.Take(Shown).Select(m => m.Display));
        return messages.Count > Shown ? $"{names} ve {messages.Count - Shown} yorum daha" : names;
    }

    private string ZeroPriceQuestion()
        => _zeroPricePending.Count == 1
            ? $"Fiyat 0 TL. '{_zeroPricePending[0].Message.Display}' etiketi 0 TL ile yazılsın mı?"
            : $"Fiyat 0 TL. {_zeroPricePending.Count} yorum 0 TL ile yazılsın mı? {NameList(_zeroPricePending.Select(p => p.Message).ToList())}";

    private DispatcherTimer? _heroTimer;

    private void EnsureHeroTimer()
    {
        if (_heroTimer is not null) return;
        // 1 sn: yayın süresi ve duvar saati saniye çözünürlüğünde. Sayaç
        // sorguları da burada tazeleniyor ki dışarıdan (senkron, iptal)
        // gelen değişiklikler de yakalansın.
        _heroTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => RefreshHeroStats(), _dispatcher);
        _heroTimer.Start();
    }

    /// <summary>
    /// Hero'daki dört sayaç + süre/saat. Test'ten de çağrılabilsin diye
    /// public — zamanlayıcıyı beklemeden doğrulanabiliyor.
    /// </summary>
    public void RefreshHeroStats()
    {
        // BAŞTA: metot oturum yokken erken dönüyor — sonda olsa durum satırı yayın dışında donardı.
        RefreshSyncStatusThrottled();
        RefreshPrintedConnectivity();
        RefreshRemoteSessionsThrottled();   // W2-09: "son sinyal" yaşı ve eşik uygunluğu dakikada bir

        QueueCount = PrintQueue.Count;
        ClockText = DateTime.Now.ToString("HH:mm");

        var session = _sessions.GetActive();
        if (session is null)
        {
            ProductOrderCount = 0;
            SessionLabelCount = 0;
            SessionRevenue = 0m;
            StreamDurationText = "";
            return;
        }

        var elapsed = TimeSpan.FromSeconds(Math.Max(0, _clock.UnixNow() - session.StartedAt));
        StreamDurationText = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";

        var totals = _labelRepo.GetSessionTotals(session.Id);
        SessionLabelCount = totals.PrintedCount;
        SessionRevenue = totals.TotalAmount;

        ProductOrderCount = EffectiveCode is { } code
            ? _labelRepo.CountSessionLabelsByCode(session.Id, code)
            : 0;
    }

    /// <summary><see cref="RefreshHeroStats"/>'ın kapısı: durum satırı en çok 5 sn'de bir tazelenir
    /// (ilk çağrı hemen). Çağrı sayılmaz — hero zamanlayıcısı (1 sn), toplu baskı ve kuyruğa ekleme
    /// (<c>PrintQueue.CollectionChanged</c>) hepsi tetikler; sorgular UI iş parçacığında koşar.</summary>
    private void RefreshSyncStatusThrottled()
    {
        var now = SyncTicks();
        if (_lastSyncRefreshAt is { } last && now - last < SyncRefreshIntervalMs) return;
        _lastSyncRefreshAt = now;
        RefreshSyncStatus();
    }

    /// <summary>
    /// Senkron durum satırı (D3). Bekleyen sayım yalnız metinde gösterilecekse koşar (takılı/yetişen
    /// satırda yok). Lisans yoksa (deneme sürümü — senkron hiç koşmaz) nötr satır, sorgu yok.
    ///
    /// <para><b>Hata yalıtımı:</b> kurucudan, zamanlayıcıdan ve <c>PrintQueue.CollectionChanged</c>'den
    /// (<c>WriteOrders</c> içinde) çağrılır. Senkron sorgusunun hatası kabuğun açılmasını
    /// engellememeli, üst üste MessageBox açmamalı, çok varyantlı etiket yazımını yarıda kesmemeli:
    /// yakalanır, satır sarı "Senkron durumu okunamadı" olur, hata serisi başına bir uyarı yazılır.</para>
    ///
    /// <para><b>Bilinen sınır:</b> girişten ya da hesap değişiminden sonra ~30 sn (akış servisinin bir
    /// sonraki turuna dek) satır önceki durumu yansıtabilir.</para>
    /// </summary>
    public void RefreshSyncStatus()
    {
        if (_syncStatus is null || _pendingCount is null) return;
        try
        {
            if (SyncLicenseKey() is null)
            {
                ApplySyncStatus(Services.Sync.SyncStatusFormatter.NoLicense, default);
                RefreshSalesSyncStatus(0);
            }
            else
            {
                var attention = _attention?.Invoke() ?? default;
                ApplySyncStatus(Services.Sync.SyncStatusFormatter.Format(
                    _pendingCount, _syncStatus.Snapshot(), DateTimeOffset.UtcNow, attention), attention);
                RefreshSalesSyncStatus(attention.SkippedSalesFeedItems);   // yalnız mod On'da görünür (§5.7)
            }
            _syncReadFailing = false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!_syncReadFailing)
                _log.LogWarning(ex, "Senkron durum satırı okunamadı; sonraki tazelemede yeniden denenecek");
            _syncReadFailing = true;
            ApplySyncStatus(Services.Sync.SyncStatusFormatter.ReadFailed, default);
        }
    }

    private void ApplySyncStatus(Services.Sync.SyncStatusFormatter.Status status, SyncAttention attention)
    {
        SyncStatusText = status.Text;
        IsSyncHealthy = status.Healthy;
        SyncStatusTooltip = Services.Sync.SyncStatusFormatter.Tooltip(status, attention);
    }

    /// <summary>Senkronun gördüğü lisans (<c>ICurrentLicenseProvider</c> ile aynı kaynak); boş ya da
    /// boşluk = lisans yok (D1 incelemesi).</summary>
    private string? SyncLicenseKey()
        => _licenseService.CurrentLicense?.LicenseKey is { } key && !string.IsNullOrWhiteSpace(key) ? key : null;

    /// <summary>
    /// Kapanışta gönderilmemiş kayıt uyarısı (Faz 0, D5). <c>MainWindow.OnClosing</c> çağırır (kabuk
    /// kuruluyken, çekiliş denetiminden sonra); "gönder ve kapat"ı pencere koşar
    /// (<see cref="Services.Sync.SyncFlushService"/>). Sayı ve durum metni durum satırıyla AYNI
    /// kaynaktan: bekleyen sayaç, dikkat sayacı ve izleyicinin tek kilitli anlık görüntüsü
    /// (<see cref="Services.Sync.SyncStatusFormatter"/>) — çevrimdışı bilgisayarda "gönder ve
    /// kapat"ın işe yaramayacağı uyarının kendisinden okunur.
    ///
    /// <para><b>Sormadan kapanır:</b> senkron bağlı değilse; lisans yoksa (deneme sürümü — senkron hiç
    /// koşmaz, bütün müşteriler "bekliyor" sayılır ve uyarı hiç geçmezdi); bekleyen yoksa; sayım
    /// okunamazsa (yerel veritabanı hatası — gönderim de aynı veritabanını okuyacaktı). Kapanış
    /// engellenmez: kayıtlar yerelde kalır, bu bilgisayar bir sonraki açılışta gönderir.</para>
    /// </summary>
    public Services.Sync.CloseSyncChoice ConfirmCloseWithUnsentRecords()
    {
        if (_syncStatus is null || _pendingCount is null || SyncLicenseKey() is null)
            return Services.Sync.CloseSyncChoice.Close;

        int pending;
        Services.Sync.SyncStatusFormatter.Status status;
        try
        {
            pending = _pendingCount();
            if (pending <= 0) return Services.Sync.CloseSyncChoice.Close;
            // Kalıcı uyarılar da kenar çubuğundaki gibi (D5 incelemesi): metin satırla birebir aynı.
            status = Services.Sync.SyncStatusFormatter.Format(pending, _syncStatus.Snapshot(), DateTimeOffset.UtcNow,
                _attention?.Invoke() ?? default);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex,
                "Kapanışta gönderilmemiş kayıt sayılamadı; sorulmadan kapatılıyor (kayıtlar yerelde kalır, sonraki açılışta gider)");
            return Services.Sync.CloseSyncChoice.Close;
        }

        var answer = _dialogs.ConfirmYesNoCancel(
            $"{pending} kayıt henüz sunucuya gitmedi.\n" +
            $"Senkron durumu: {status.Text}\n\n" +
            $"Evet: gönder ve kapat (en fazla {(int)Services.Sync.SyncFlushService.CloseBudget.TotalSeconds} sn)\n" +
            "Hayır: yine de kapat — kayıtlar kaybolmaz, bu bilgisayar bir sonraki açılışta gönderir\n" +
            "İptal: kapatma",
            "Gönderilmemiş kayıt var");
        return answer switch
        {
            true => Services.Sync.CloseSyncChoice.FlushThenClose,
            false => Services.Sync.CloseSyncChoice.Close,
            null => Services.Sync.CloseSyncChoice.Cancel,
        };
    }

    private const string ResyncTitle = "Senkronu baştan al";

    /// <summary>D5b: yayın sürerken kapalı — bütün müşterilerin yeniden gönderimi sipariş senkronuyla
    /// sunucunun hız sınırını paylaşır (<see cref="IsStreamActive"/> değişince yeniden değerlendirilir).</summary>
    private bool CanResyncCustomers() => !IsStreamActive;

    /// <summary>
    /// D5b — destek eylemi ("Diğer" menüsü): müşteri senkronunu baştan al. Veri silinmez; işi arka plan
    /// servisi yapar, birkaç dakika "Gönderiliyor (N)" ve "Güncelleniyor…" görünmesi normal. Yayın
    /// sürerken kullanılamaz (<see cref="CanResyncCustomers"/>; yine de çağrılırsa nedeni söylenir).
    /// Sıfırlama arayüz iş parçacığı dışında koşar (süren turu bekler; imleç yazımları SQLite yazma
    /// kilidini bekleyebilir).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanResyncCustomers))]
    private async Task ResyncCustomersAsync()
    {
        if (_customerPull is not { } pull) return;
        if (_sessions.GetActive() is not null)
        {
            _dialogs.Show("Yayın sürerken müşteri senkronu baştan alınamaz — yayını bitirdikten sonra dene.",
                ResyncTitle);
            return;
        }
        if (!_dialogs.Confirm(
                "Müşteri senkronu baştan alınacak: bu bilgisayardaki bütün müşteriler sunucuya yeniden " +
                "gönderilir ve diğer bilgisayarların değişiklikleri baştan indirilir. Hiçbir kayıt silinmez; " +
                "birkaç dakika durum satırında \"Gönderiliyor\" ve \"Güncelleniyor\" görünmesi normal.\n\n" +
                "Yalnız destek istediğinde kullan. Devam edilsin mi?",
                ResyncTitle))
            return;

        bool done;
        try
        {
            done = await Task.Run(() => pull.RequestFullResyncAsync(CancellationToken.None));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Destek: müşteri senkronu baştan alınamadı");
            _dialogs.Show($"Müşteri senkronu baştan alınamadı: {ex.Message}", ResyncTitle, DialogSeverity.Warning);
            return;
        }
        if (!done)
        {
            _dialogs.Show("Lisans bulunamadı — senkron baştan alınamadı.", ResyncTitle, DialogSeverity.Warning);
            return;
        }
        RefreshSyncStatus();
    }

    [ObservableProperty] private string _activePriceText = "0";
    [ObservableProperty] private string _streamStatusLabel = "Yayın aktif değil";
    /// <summary>
    /// Üst bardaki tek yayın butonu bunu okur: kapalıyken "Yayın Başlat",
    /// açıkken "Yayını Bitir". <see cref="UpdateStreamStatusLabel"/> ile
    /// birlikte güncellenir — iki ayrı yerden set edilmesin.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResyncCustomersCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenOffBroadcastLabelsCommand))]   // W04: canlı yayında yalnız sayaç
    private bool _isStreamActive;
    [ObservableProperty] private bool _isGiveawayActive;
    [ObservableProperty] private bool _canStartGiveaway;
    [ObservableProperty] private LabelViewModel? _selectedQueueItem;

    private string? _activeGiveawayId;
    // Çekiliş kazanan etiketinde basılacak "çekiliş kodu" = başlatırken girilen
    // keyword. WinnersDrawn event'i keyword taşımadığı için burada tutulur.
    private string? _activeGiveawayKeyword;

    /// <summary>
    /// When the user clicks the "Yedek+" chip on a label, this stays set until
    /// they pick a chat message (or press ESC). The chat double-click handler
    /// branches on <see cref="IsInBackupSelectionMode"/> to route the click to
    /// <see cref="AssignChatAsBackup"/> instead of the normal queue-add flow.
    /// Cleared when assignment completes, ESC is pressed, or focus leaves the
    /// queue/chat panels for too long.
    /// </summary>
    [ObservableProperty] private LabelViewModel? _backupTargetLabel;

    public bool IsInBackupSelectionMode => BackupTargetLabel is not null;

    public string? BackupModeBanner => BackupTargetLabel is null
        ? null
        : $"Yedek modu: '{BackupTargetLabel.Handle}' etiketi için chat'ten birini seç (ESC iptal)";

    partial void OnBackupTargetLabelChanged(LabelViewModel? value)
    {
        OnPropertyChanged(nameof(IsInBackupSelectionMode));
        OnPropertyChanged(nameof(BackupModeBanner));
    }

    [ObservableProperty] private bool _isLicenseWritable = true;
    [ObservableProperty] private string _licenseStatusText = "";
    [ObservableProperty] private Brush _licenseStatusBrush = Brushes.Gray;

    /// <summary>Non-null when the heartbeat has failed enough consecutive
    /// times that the operator should know "license server unreachable".
    /// Bound by MainShellView.xaml to a yellow banner above the queue.</summary>
    [ObservableProperty] private string? _serverOfflineBanner;

    /// <summary>Non-null when the active license has fewer than 7 days
    /// remaining. Yellow banner — week's heads-up to renew.</summary>
    [ObservableProperty] private string? _licenseExpiryBanner;

    /// <summary>3-state chat ingestion health dot. "ok" / "idle" / "off".
    /// Polled by a 5s DispatcherTimer (see UpdateChatHealth).</summary>
    [ObservableProperty] private string _chatHealthState = "off";
    [ObservableProperty] private string _chatHealthTooltip = "Chat takibi kapalı (yayın aktif değil)";

    // Canlı izleyici sayısı göstergesi (üst bar). Tüm platformların taze
    // sayılarının toplamı; tooltip platform kırılımını gösterir.
    [ObservableProperty] private string _viewerCountText = "0";
    [ObservableProperty] private string _viewerCountTooltip = "";
    [ObservableProperty] private bool _viewerCountVisible;

    [ObservableProperty] private int _newIntakeSubmissionsCount;

    public bool HasNewIntakeSubmissions => NewIntakeSubmissionsCount > 0;

    partial void OnNewIntakeSubmissionsCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasNewIntakeSubmissions));

        // Yeni form kaydı eşitlendi: yayın sırasında formu dolduran kişinin ekrandaki satırları da
        // "Kayıtlı"ya dönsün. 0 = kayıt çekmecesi açılınca yapılan sıfırlama; yeni kayıt değil, sorgulanmaz.
        if (value > 0) RefreshChatSenderMarks();
    }

    public IAsyncRelayCommand OpenAccountCommand { get; private set; } = null!;
    public IAsyncRelayCommand OpenIntakeSubmissionsCommand { get; private set; } = null!;
    public IAsyncRelayCommand OpenDekontEkleCommand { get; private set; } = null!;

    private readonly YouTubeModerationService? _youTubeModeration;
    private readonly FacebookModerationService? _facebookModeration;

    public MainShellViewModel(
        IChatBus bus,
        LabelService labels,
        StreamSessionService sessions,
        ILabelPrinter printer,
        CustomerService customers,
        CustomerRepository customerRepo,
        LabelRepository labelRepo,
        IClock clock,
        ProductCardViewModel productCard,
        GiveawayService giveaways,
        GiveawayBannerViewModel banner,
        LicenseService licenseService,
        IntakeFormSyncService intakeSync,
        SettingsStore settingsStore,
        IDialogService dialogs,
        YouTubeModerationService? youTubeModeration = null,
        AnimationCatalogClient? animationCatalogClient = null,
        ExtensionBridgeServer? bridge = null,
        ViewerCountTracker? viewers = null,
        FacebookModerationService? facebookModeration = null,
        Services.Drawers.IDrawerService? drawers = null,
        Services.Pages.IPageService? pages = null,
        Services.Sync.SyncStatusTracker? syncStatus = null,
        Services.Sync.SyncPendingCounter? pendingCounter = null,
        ILogger<MainShellViewModel>? log = null,
        Services.Sync.CustomerChangesPullService? customerPull = null,
        Services.PriceCorrection.CorrectedPaymentRequests? paymentFollowUp = null,
        Services.PriceCorrection.PrintedLabelsNavigator? printedNavigator = null,
        Services.Sync.SessionOrderSyncService? orderSync = null,
        Services.Sync.SalesChangesPullService? salesPull = null,
        Services.Sales.ILabelEditor? labelEditor = null,
        RemoteSessionsViewModel? remoteSessions = null,
        OrderDeck.Chat.Ingestors.Instagram.InstagramHealthMonitor? instagramHealth = null,
        OrderDeck.Core.Chat.ChatSourceMonitor? chatSources = null,
        OrderDeck.Core.Chat.ChatReconnectSignal? chatReconnect = null,
        Func<GelenOdemelerViewModel>? gelenOdemelerFactory = null,
        Services.Sync.IBankStateSource? bankStateSource = null,
        Services.Sync.CatalogSyncService? catalogSync = null,
        BroadcastCodeResolver? codeResolver = null)
    {
        _paymentFollowUp = paymentFollowUp;
        _printedNavigator = printedNavigator;
        PrintedLabels = new PrintedLabelsViewModel(labelRepo,
            paymentFollowUp is null ? null : paymentFollowUp.Badges,
            customerRepo.GetPersonSearchTerms);
        if (_printedNavigator is not null) _printedNavigator.Requested += OnPrintedLabelsRequested;
        _dialogs = dialogs;
        _drawers = drawers;
        _gelenOdemelerFactory = gelenOdemelerFactory;
        _bankStateSource = bankStateSource;
        _pages = pages;
        _customerPull = customerPull;
        // İlk RefreshHeroStats'tan (kurucunun sonu) önce: açılışta durum satırı hemen dolsun.
        _syncStatus = syncStatus;
        _pendingCount = pendingCounter is null ? null : pendingCounter.Count;
        _attention = pendingCounter is null ? null : pendingCounter.Attention;
        _log = log ?? NullLogger<MainShellViewModel>.Instance;
        _labels = labels;
        // W2-05 (spec 2026-10-13 §5.3): Basılanlar'ın toplu iptali, yeniden baskısı ve yedek çekmecesi bunun
        // üzerinden; mod Off'ta bugünkü LabelService çağrısı. DI yönlendiriciyi verir, testlerin çoğu yalnız yerel.
        _editor = labelEditor ?? new Services.Sales.LocalLabelEditor(labels);
        PrintedLabels.SelectionChanged += (_, _) => RefreshPrintedEditAvailability();
        _sessions = sessions;
        _printer = printer;
        _customers = customers;
        _customerRepo = customerRepo;
        _labelRepo = labelRepo;
        _clock = clock;
        ProductCard = productCard;
        _giveaways = giveaways;
        // Çekiliş kazananları belirlenince otomatik kazanan etiketi bas (ad + kod).
        // Hem manuel (DrawGiveawayNow) hem otomatik (süre dolunca) çekilişi kapsar.
        _giveaways.WinnersDrawn += OnGiveawayWinnersDrawn;
        _bridge = bridge;
        _viewers = viewers;
        // Kurucu aşağıda EnsureChatFlushTimer() üzerinden UpdateChatHealth'i eşzamanlı çağırır: izleyiciler ondan önce.
        _instagramHealth = instagramHealth;
        _chatSources = chatSources;
        _chatReconnect = chatReconnect;
        _youTubeModeration = youTubeModeration;
        _facebookModeration = facebookModeration;
        Banner = banner;
        _dispatcher = Dispatcher.CurrentDispatcher;
        // W1-08: etiket gönderiminin sonucu (reddedilen değişiklik, imha edilecek kâğıt) — _dispatcher'dan sonra.
        _orderSync = orderSync;
        if (_orderSync is not null) _orderSync.PushOutcome += OnSalesPushOutcome;
        // W2-03: satış akışından inen değişiklikler (kuyruk kopyaları, Basılanlar, sayaçlar) — _dispatcher'dan sonra.
        _salesPull = salesPull;
        // W2-09: uzak yayın çipleri ve force-end (§5.7) — her akış turundan sonra ayna yeniden okunur.
        RemoteSessions = remoteSessions;
        if (_salesPull is not null)
        {
            _salesPull.SalesChanged += OnSalesChanged;
            _salesPull.PendingCommandsSettled += OnPendingCommandsSettled;   // W2-07: imha ve kalıcı ret şeridi
            _salesPull.TourCompleted += OnSalesTourCompleted;
            _salesPull.FirstCatchUpCompleted += OnFirstCatchUpCompleted;     // W2-10: ilk yetişmenin şeridi
            _salesPull.ModeOffStarted += OnSalesModeOffStarted;              // W2-11: "Senkron kapatıldı; ekran yenileniyor."
            _salesPull.ModeOffFinished += OnSalesModeOffFinished;
        }
        // §5.6-4: devir kilidi süresinde alınamayan kâğıt satırlarının arka planda biten işareti aynı şeride (uyarı,
        // imha listesi, yazılamayan kayıt) — _dispatcher'dan sonra.
        _editor.DeferredPrintSettled += OnPendingCommandsSettled;
        // M1 (W04/W06): kartın komutla yazdığı satış ve iptal akış olayı üretmez; "Yayın dışı (N)" kartın hangi yoldan
        // açıldığından bağımsız tazelenir — _dispatcher'dan sonra.
        _editor.CommandLabelsWritten += OnCommandLabelsWritten;
        // _settingsStore must be assigned BEFORE EnsureChatFlushTimer() because
        // that method calls UpdateChatHealth() synchronously, which reads
        // _settingsStore. Previously a first-chance NRE leaked here (caught by
        // UpdateChatHealth's defensive catch) and the chat health dot stuck on
        // "off" until the next timer tick.
        _settingsStore = settingsStore;
        _animationCatalogClient = animationCatalogClient;
        _intakeSync = intakeSync;
        _intakeSync.SubmissionsSynced += OnIntakeSubmissionsSynced;

        ChatView = CollectionViewSource.GetDefaultView(ChatMessages);
        ChatView.Filter = ChatFilter;
        _codeResolver = codeResolver;
        _catalogSync = catalogSync;
        if (_catalogSync is not null) _catalogSync.CatalogReplaced += OnCatalogReplaced;

        _busSubscription = bus.Subscribe(OnChatMessage);
        EnsureChatFlushTimer();
        _licenseService = licenseService;
        _licenseService.StatusChanged += OnLicenseStatusChanged;
        _licenseService.HeartbeatStateChanged += OnHeartbeatStateChanged;
        UpdateLicenseUiFromService();
        UpdateServerOfflineBanner();

        Banner.AutoDrawRequested += OnBannerAutoDrawRequested;

        SelectedQueueItems.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(PrintButtonLabel));
            OnPropertyChanged(nameof(DeleteButtonLabel));
            OnPropertyChanged(nameof(HasQueueSelection));
            OnPropertyChanged(nameof(ShowQueueFixPrice));
        };

        OpenAccountCommand = new AsyncRelayCommand(OpenAccountAsync);
        OpenIntakeSubmissionsCommand = new AsyncRelayCommand(OpenIntakeSubmissionsAsync);
        OpenDekontEkleCommand = new AsyncRelayCommand(OpenDekontEkleAsync);

        UpdateStreamStatusLabel();
        RememberPrice(PriceSource.Empty);
        UpdateGiveawayCanStart();
        ReloadQueueFromActiveSession();
        RefreshPrintedLabels();
        RefreshOffBroadcastLabels();   // W04: "Yayın dışı (N)" açılışta önceki eşitlemenin indirdiklerini sayar

        // Kuyruk her değiştiğinde (ekleme, silme, iptal, yazdırma) hero
        // sayaçları tazelenir — tek yerden, çağrı noktalarını serpiştirmeden.
        PrintQueue.CollectionChanged += (_, _) => RefreshHeroStats();
        EnsureHeroTimer();
        RefreshHeroStats();

        if (_bankStateSource is not null) _bankStateSource.BankStateChanged += OnBankStateChanged;
        RefreshBankUi();
    }

    // Background queue of chat messages awaiting a UI flush. Bounded so a
    // sudden spike (1500 viewers all typing at once) can't blow heap before
    // the dispatcher gets around to draining; 1000 is ~30 seconds at our
    // worst projected throughput.
    private readonly System.Collections.Concurrent.ConcurrentQueue<ChatMessage> _pendingChat = new();
    private const int PendingChatHardCap = 1000;
    // 100 ms batch window: at 30 msg/sec we coalesce 3 messages per dispatcher
    // hop instead of doing 30 individual BeginInvokes per second. Lower than
    // ~120 ms keeps the chat feeling live; above that the auctioneer notices
    // the lag before clicks register.
    private static readonly TimeSpan ChatFlushInterval = TimeSpan.FromMilliseconds(100);
    private System.Windows.Threading.DispatcherTimer? _chatFlushTimer;

    // Chat health surface (status-bar dot). Set on every incoming message;
    // a 5s timer compares it against the configured handle + active session
    // to derive the 3-state UI signal. Volatile so the publishing thread
    // (chat bus subscriber) and the polling timer agree without a lock.
    private DateTime _lastChatMessageAtUtc = DateTime.MinValue;
    private static readonly TimeSpan ChatHealthPollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ChatHealthIdleThreshold = TimeSpan.FromSeconds(60);
    private System.Windows.Threading.DispatcherTimer? _chatHealthTimer;

    private void OnChatMessage(ChatMessage m)
    {
        // Hot path: never block the publisher. Just enqueue + drop oldest if
        // the queue is full (rather than letting it grow unbounded under a
        // pathological burst).
        _pendingChat.Enqueue(m);
        while (_pendingChat.Count > PendingChatHardCap && _pendingChat.TryDequeue(out _)) { }
        _lastChatMessageAtUtc = DateTime.UtcNow;
    }

    private void EnsureChatFlushTimer()
    {
        if (_chatFlushTimer is not null) return;
        _chatFlushTimer = new System.Windows.Threading.DispatcherTimer(
            ChatFlushInterval, System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => DrainPendingChat(), _dispatcher);
        _chatFlushTimer.Start();

        // Separate timer for the chat-health dot. Cheap (one comparison +
        // two settings reads every 5s); deliberately not piggy-backing on
        // ChatFlushTimer because that one fires 10×/sec at Background
        // priority and we don't need that resolution for a status dot.
        _chatHealthTimer = new System.Windows.Threading.DispatcherTimer(
            ChatHealthPollInterval, System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => UpdateChatHealth(), _dispatcher);
        _chatHealthTimer.Start();
        UpdateChatHealth();
    }

    // İzleyici sayısı "tazelik" penceresi — bir platform bu süre içinde rapor
    // etmediyse toplamdan düşer (sekme kapandı / scraper takıldı).
    private static readonly TimeSpan ViewerFreshness = TimeSpan.FromSeconds(30);
    private static readonly System.Globalization.CultureInfo TrCulture =
        System.Globalization.CultureInfo.GetCultureInfo("tr-TR");

    private static string PlatformDisplayName(string p) => p.ToLowerInvariant() switch
    {
        "instagram" => "Instagram",
        "tiktok" => "TikTok",
        "facebook" => "Facebook",
        "youtube" => "YouTube",
        _ => p,
    };

    private void UpdateViewerCount()
    {
        if (_viewers is null) { ViewerCountVisible = false; return; }
        bool hasActiveSession;
        try { hasActiveSession = _sessions.GetActive() is not null; }
        catch { ViewerCountVisible = false; return; }

        var snap = _viewers.GetSnapshot(ViewerFreshness);
        if (!hasActiveSession || snap.Total <= 0) { ViewerCountVisible = false; return; }

        ViewerCountText = snap.Total.ToString("N0", TrCulture);
        var sb = new System.Text.StringBuilder();
        foreach (var p in snap.PerPlatform)
        {
            if (sb.Length > 0) sb.Append("  ·  ");
            sb.Append(PlatformDisplayName(p.Platform)).Append(' ')
              .Append(p.Count.ToString("N0", TrCulture));
        }
        ViewerCountTooltip = sb.ToString();
        ViewerCountVisible = true;
    }

    internal void UpdateChatHealth()
    {
        UpdateViewerCount();

        bool hasActiveSession;
        bool hasYouTubeHandle;
        string? printerName;
        try
        {
            hasActiveSession = _sessions.GetActive() is not null;
            var settings = _settingsStore.Load();
            hasYouTubeHandle = !string.IsNullOrWhiteSpace(settings.YouTubeChannelHandle);
            printerName = settings.PrinterName;
        }
        catch
        {
            // Defensive: test harnesses sometimes wire mock services that
            // throw on these calls (e.g. SQLite-less builds). Treat as "off"
            // rather than poisoning the dispatcher with an NRE.
            ChatHealthState = "off";
            ChatHealthTooltip = "Chat takibi kapalı";
            return;
        }

        // 5 sn'lik nabız: SettingsStore.Load() önbeleksiz (her çağrıda disk
        // okuması) — bu yüzden 1 sn'lik hero zamanlayıcısına DEĞİL buraya bindi.
        // Sohbet kaynakları (platformlar + Instagram) bir kez değerlendirilir; şerit, kenar çubuğu ve üst nokta
        // bu sonucu okur.
        EvaluateChatStatus(hasActiveSession);
        RefreshConnections();
        RefreshPrinterStatus(printerName);

        var hasAnyChatSource = hasActiveSession; // bridge ingestor is always on

        // 3-state signal:
        // off  — operator hasn't started a stream OR has no chat source wired
        //        (e.g. session active but no YouTube handle and the Chrome
        //        extension hasn't connected). Gray dot, no alarm.
        // idle — chat source is supposed to be running but no message has
        //        arrived in 60s. Yellow dot — could be a quiet moment, could
        //        be the scraper is wedged.
        // ok   — at least one message in the last 60s. Green dot.
        if (!hasAnyChatSource)
        {
            ChatHealthState = "off";
            ChatHealthTooltip = "Chat takibi kapalı (yayın aktif değil)";
            return;
        }

        var elapsed = DateTime.UtcNow - _lastChatMessageAtUtc;
        if (_lastChatMessageAtUtc != DateTime.MinValue && elapsed < ChatHealthIdleThreshold)
        {
            var seconds = (int)elapsed.TotalSeconds;
            ChatHealthState = "ok";
            ChatHealthTooltip = $"Chat aktif (son mesaj {seconds}sn önce)";
        }
        else
        {
            ChatHealthState = "idle";
            var sourceList = hasYouTubeHandle
                ? "YouTube + eklenti köprüsü"
                : "eklenti köprüsü";
            ChatHealthTooltip = _lastChatMessageAtUtc == DateTime.MinValue
                ? $"Chat takibi açık ({sourceList}) — henüz mesaj yok"
                : $"Chat takibi açık ({sourceList}) — son mesaj 60sn'den uzun süre önce, scraper takılmış olabilir";
        }

        // Bir sohbet kaynağında üst noktayı sarartan durum (Instagram §8.6.4; 2026-11-24 §5.4 ile YouTube, Facebook
        // ve TikTok da): "ok" sararır ve ipucu yalnız kaynağın cümlesidir ("diğer kaynaklar akıyor" denmez: "ok"
        // susan kaynağın kendi mesajlarından da gelebilir); "idle" aynı kalır, cümle mevcut ipucunun önüne yazılır.
        // "off"ta (oturum yok) buraya gelinmez.
        if (ChatStatusTopDotTooltip() is { } sourceTooltip)
        {
            ChatHealthTooltip = ChatHealthState == "ok"
                ? sourceTooltip
                : sourceTooltip + "\n" + ChatHealthTooltip;
            ChatHealthState = "idle";
        }
    }

    // internal: testler, veri yolundan giren mesajı zamanlayıcıyı beklemeden listeye boşaltabilsin diye.
    internal void DrainPendingChat()
    {
        if (_pendingChat.IsEmpty) return;

        // Pull everything currently queued; keep new arrivals for the next tick.
        var batch = new System.Collections.Generic.List<ChatMessage>(_pendingChat.Count);
        while (_pendingChat.TryDequeue(out var m)) batch.Add(m);

        foreach (var m in batch)
        {
            // İki işaret tek depo çağrısından: kara liste (iki yazım, "ad"/"@ad" — Ağustos–Ekim'de
            // "@ad" satırında kara listeye alınanlar da) ve "Kayıtlı" (kişi düzeyinde telefon).
            var marks = _customerRepo.GetChatSenderMarks(m.Platform, m.Username);
            ChatMessages.Add(new ChatMessageViewModel(m, marks.IsBlacklisted, marks.IsRegistered));

            // Forward to active giveaway. Same per-message work as before;
            // batching only saves dispatcher overhead, not domain logic.
            if (_activeGiveawayId is not null)
                _giveaways.AddParticipantFromChat(_activeGiveawayId, m);
        }

        // Trim once after the batch instead of once per message.
        while (ChatMessages.Count > MaxChatMessages) ChatMessages.RemoveAt(0);
    }

    private void OnLicenseStatusChanged(object? sender, LicenseStatus status)
    {
        // Marshal to UI thread
        if (System.Windows.Application.Current?.Dispatcher is { } d && !d.CheckAccess())
        {
            d.InvokeAsync(UpdateLicenseUiFromService);
            return;
        }
        UpdateLicenseUiFromService();
    }

    private void OnHeartbeatStateChanged(object? sender, EventArgs e)
    {
        if (System.Windows.Application.Current?.Dispatcher is { } d && !d.CheckAccess())
        {
            d.InvokeAsync(UpdateServerOfflineBanner);
            return;
        }
        UpdateServerOfflineBanner();
    }

    private void UpdateServerOfflineBanner()
    {
        // 2+ consecutive failures = at least one full heartbeat interval (1h
        // by default) of unreachable. Single transient miss is normal and
        // not worth alarming the operator about. Status comes through the
        // existing pipeline anyway (OfflineGrace state).
        var fails = _licenseService.ConsecutiveHeartbeatFailures;
        if (fails >= 2)
        {
            var lastSuccess = _licenseService.LastHeartbeatSuccessAt is { } s
                ? s.LocalDateTime.ToString("HH:mm")
                : "—";
            ServerOfflineBanner =
                $"Lisans sunucusu erişilemiyor ({fails}× başarısız, son başarılı kontrol {lastSuccess}). " +
                "Çevrimdışı çalışma modunda yayına devam edebilirsin; sunucuya " +
                $"{_licenseService.OfflineGraceDays} gün ulaşılamazsa yayın, etiket ve çekiliş işlemleri kapanır.";
        }
        else
        {
            ServerOfflineBanner = null;
        }
    }

    private void UpdateLicenseUiFromService()
    {
        var status = _licenseService.CurrentStatus;
        IsLicenseWritable = status.IsWritable();
        (LicenseStatusText, LicenseStatusBrush) = status switch
        {
            LicenseStatus.Active        => ($"Lisans aktif — {_licenseService.CurrentLicense?.RemainingDaysAtLastCheck ?? 0} gün",
                                             (Brush)Brushes.SeaGreen),
            LicenseStatus.OfflineGrace  => ("Çevrimdışı (grace)", Brushes.Goldenrod),
            LicenseStatus.OfflineExpired or LicenseStatus.ExpiredOnline or LicenseStatus.Revoked
                                        => ("Lisans gerekli", Brushes.Crimson),
            LicenseStatus.NoLicense     => ("Lisans yok", Brushes.Gray),
            LicenseStatus.TrialActive   => ($"Deneme: {RemainingTrialDays()} gün kaldı", (Brush)Brushes.DodgerBlue),
            LicenseStatus.TrialExpired  => ("Deneme süresi doldu — Lisans gerekli", Brushes.Crimson),
            _                           => ("Başlatılıyor", Brushes.Gray)
        };
        UpdateLicenseExpiryBanner();
        RefreshBankUi();
    }

    private void UpdateLicenseExpiryBanner()
    {
        // Active license expiring soon → operator needs at least a week to
        // renew. Trial expiry is already loud (status text + crimson brush)
        // so we only banner the silent "active but about to flip to
        // OfflineExpired" case.
        if (_licenseService.CurrentStatus == LicenseStatus.Active &&
            _licenseService.CurrentLicense is { } lic &&
            lic.RemainingDaysAtLastCheck >= 0 &&
            lic.RemainingDaysAtLastCheck <= 7)
        {
            var d = lic.RemainingDaysAtLastCheck;
            LicenseExpiryBanner = d == 0
                ? "Lisansın bugün doluyor — yenilemezsen yarın YouTube chat ve premium özellikler kapanacak."
                : $"Lisansın {d} gün içinde dolacak — yenilemezsen YouTube chat ve premium özellikler kapanacak.";
        }
        else
        {
            LicenseExpiryBanner = null;
        }
    }

    private int RemainingTrialDays()
    {
        if (_licenseService.CurrentTrial is OrderDeck.Licensing.Trial.TrialState.Active a)
            return a.RemainingDays;
        return 0;
    }

    partial void OnIsLicenseWritableChanged(bool value)
    {
        _writeGeneration++;
        ObserveSession(_sessions.GetActive()?.Id);
        if (value) ApplyCodePrice(resetIfMissing: true);
        // Refresh CanExecute on all write commands that depend on license state
        (StartStreamCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        (EndStreamCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        (PrintCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        (RemoveSelectedFromQueueCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        (ClearQueueCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        (StartGiveawayCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        (DrawGiveawayNowCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        (CancelGiveawayCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        (AddChatSenderToBlacklistCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        (AddQueueRowToBlacklistCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        (DeleteSelectedFromQueueViaShortcutCommand as IRelayCommand)?.NotifyCanExecuteChanged();
        FixQueuePriceCommand.NotifyCanExecuteChanged();
        ConfirmCodePriceCommand.NotifyCanExecuteChanged();
        FixPrintedPriceCommand.NotifyCanExecuteChanged();
        ReprintPrintedCommand.NotifyCanExecuteChanged();
        CancelPrintedCommand.NotifyCanExecuteChanged();
        OpenOffBroadcastLabelsCommand.NotifyCanExecuteChanged();
    }

    private void OnIntakeSubmissionsSynced(object? sender, int count)
    {
        // UI thread dispatch (Phase 4b pattern)
        if (System.Windows.Application.Current?.Dispatcher is { } d && !d.CheckAccess())
        {
            d.InvokeAsync(() => NewIntakeSubmissionsCount += count);
            return;
        }
        NewIntakeSubmissionsCount += count;
    }

    private async Task OpenIntakeSubmissionsAsync()
    {
        if (_drawers is null) return;   // yalnız testte; bkz. alanın notu

        var vm = global::OrderDeck.App.App.Host.Services
            .GetRequiredService<CustomerSearchViewModel>();
        // Form kayıtları artık Platform="form" değil (çoklu-platform gerçek satırlar);
        // "kayıt olan müşteri" = telefonu/adresi olan → RegisteredOnly ile göster.
        vm.NewThisSessionCount = NewIntakeSubmissionsCount;
        vm.RegisteredOnly = true;
        // Yükleme burada, view'da değil: aynı çekmece iki ayrı ön filtreyle
        // açılıyor (bu ve OpenCustomerSearch), view kendi verisini yükleseydi
        // filtreler birbirini ezerdi.
        vm.RefreshSearch();

        await _drawers.ShowAsync("Müşteriler",
            _ => Views.Drawers.CustomerSearchDrawer.Create(vm));

        NewIntakeSubmissionsCount = 0;
    }

    private async Task OpenAccountAsync()
    {
        if (_pages is null) return;   // yalnız testte; bkz. alanın notu

        var vm = global::OrderDeck.App.App.Host.Services
            .GetRequiredService<AccountDialogViewModel>();

        // Sayfa fabrikaya Page'i geçiyor: ViewModel'in RequestClose'u
        // (çıkış yap / giriş penceresi kapandı) sayfayı kendisi kapatabilsin.
        await _pages.ShowAsync("account", "Hesap",
            p => Views.Pages.AccountPage.Create(p, vm));
        RefreshBankUi();
    }

    private void UpdateStreamStatusLabel()
    {
        var session = _sessions.GetActive();
        ObserveSession(session?.Id);
        IsStreamActive = session is not null;
        StreamStatusLabel = session is null
            ? "Yayın aktif değil"
            // session.StartedAt is unix seconds (UTC). Format the LocalDateTime
            // so the user sees the wall-clock time on their machine — formatting
            // the DateTimeOffset directly would print UTC and the user reported
            // a 3-hour shift (Europe/Istanbul = UTC+3).
            : $"Yayın aktif (başlangıç: {DateTimeOffset.FromUnixTimeSeconds(session.StartedAt).LocalDateTime:HH:mm})";
    }

    private void UpdateGiveawayCanStart()
    {
        CanStartGiveaway = _sessions.GetActive() is not null && !IsGiveawayActive;
    }

    private void ReloadQueueFromActiveSession()
    {
        PrintQueue.Clear();
        var session = _sessions.GetActive();
        if (session is null) return;
        AppendToQueue(_labels.GetQueue(session.Id));
    }

    private void AppendToQueue(System.Collections.Generic.IReadOnlyList<OrderDeck.Core.Sales.Label> labels)
    {
        if (labels.Count == 0) return;
        // Single round-trip for backup counts so each row's chip badge is
        // accurate without N+1 queries.
        var backupCounts = (System.Collections.Generic.IReadOnlyDictionary<string, int>)
            _labels.GetBackupCounts(labels.Select(l => l.Id));
        foreach (var l in labels)
        {
            var customer = _customerRepo.GetById(l.CustomerId);
            backupCounts.TryGetValue(l.Id, out var count);
            PrintQueue.Add(new LabelViewModel(l, customer?.IsBlacklisted ?? false, count));
        }
    }

    private bool CanWrite() => IsLicenseWritable;

    [RelayCommand(CanExecute = nameof(CanWrite))] private void StartStream()
    {
        if (_sessions.GetActive() is not null)
        {
            _dialogs.Show("Zaten aktif bir yayın var. Önce mevcut yayını bitir.",
                "Yayın aktif");
            return;
        }
        // Faz 0 (D4): bilgisayar değiştiren operatör, son müşteri değişiklikleri
        // (kara liste, adres — diğer bilgisayarlardan ya da müşteri
        // uygulamasından) inmeden yayına girmesin. Engellemiyoruz — internet
        // yokken de yayın yapılabilmeli. Yetişme lisansa bağlı (önceki
        // lisansınki sayılmaz); lisans yoksa (deneme sürümü) senkron hiç
        // koşmaz, soru da sorulmaz. W2-10 (spec 2026-10-13 §5.7): mod On'da
        // satış akışının ilk yetişmesi de beklenir (aynı soru).
        var syncLicenseKey = SyncLicenseKey();
        var customersPending = _syncStatus is not null && syncLicenseKey is not null
                               && !_syncStatus.IsInitialCatchUpDoneFor(syncLicenseKey);
        var salesPending = syncLicenseKey is not null && _salesPull?.IsFirstCatchUpPending() == true;
        if ((customersPending || salesPending)
            && !_dialogs.Confirm(
                "Müşteri bilgilerindeki son değişiklikler henüz inmedi (diğer bilgisayarlar / müşteri uygulaması). " +
                "İnternet yoksa yine de başlatabilirsin. Yayını başlatayım mı?",
                "Güncelleniyor"))
            return;
        var started = _sessions.Start("Yeni Yayın", new[] { "instagram", "tiktok" });
        UpdateStreamStatusLabel();
        UpdateGiveawayCanStart();
        ReloadQueueFromActiveSession();
        // W04: yayın dışı listesi yalnız yayın dışında açılır; çekmeceler kipsiz olduğu için açıkken yayın başlarsa
        // kapanır. Kuyruk yeni yayından yüklendi: listeden alınmış satırlar kuyruktan çıktı.
        OffBroadcastLabels?.RequestClose();
        RefreshOffBroadcastLabels();
        ShowActiveSessionInPrintedTab();
        ForgetStreamPrice();

        // R7-04 (PO-02): kuyruk yalnız AKTİF oturumdan yüklenir; önceki
        // yayından basılmadan kalan etiketler veride durur ama ekranda
        // görünmez. Salt bilgi uyarısı kurtarılabilirlik sağlamaz (Astra) —
        // operatör isterse etiketler yeni kuyruğa taşınır. SessionId
        // değişmez: satış eski yayının, taşınan yalnız görünürlük; baskı
        // etiket kimliğiyle çalıştığı için oturumdan bağımsız işler.
        var leftover = _labelRepo.GetUnprintedOutsideSession(started.Id);
        if (leftover.Count > 0 && _dialogs.Confirm(
                $"Önceki yayınlardan {leftover.Count} basılmamış etiket var. " +
                "Yazdırılabilmeleri için yeni kuyruğa eklensin mi?\n\n" +
                "(Eklemezsen yayın bittikten sonra müşteri geçmişinden ulaşabilirsin.)",
                "Basılmamış etiketler"))
        {
            AppendToQueue(leftover);
        }
        // §5.8: kuyruk yeni yayından yüklendi. Başka bilgisayarın bekletilen satırı (bağlantı yokken "basmadan bitir")
        // yeni yayının kuyruğuna da teklife de girmez: kuyrukta bekletilen satır kalmadıysa "kuyrukta bekliyor" notu
        // bayat — şeritten kalkar.
        ClearStaleHeldNotice();
    }

    [RelayCommand(CanExecute = nameof(CanWrite))] private async Task EndStream()
    {
        var session = _sessions.GetActive();
        if (session is null) return;

        if (IsGiveawayActive)
        {
            _dialogs.Show("Aktif çekiliş var. Önce çekilişi tamamla veya iptal et.",
                "Çekiliş aktif", DialogSeverity.Warning);
            return;
        }

        // R10-UX01: çekmece modal değil — varyant seçimi açıkken "Yayını
        // Bitir" (topbar + kısayol) erişilebilir. Kapı olmadan seçim onayı
        // kapanmış yayına etiket yazardı. Çekiliş kapısıyla aynı desen;
        // kapının kesemediği yollar için ikinci kemer AddChatToQueueAsync'in
        // onay dönüşündeki oturum doğrulaması.
        if (_variantPickerOpen)
        {
            _dialogs.Show("Bekleyen varyant seçimi var. Önce seçimi tamamla veya vazgeç.",
                "Varyant seçimi açık", DialogSeverity.Warning);
            return;
        }

        // R7-04 (PO-01): eski akış Print()'i doğrudan çağırıyordu ve Print
        // seçim varsa YALNIZ seçileni basar — yayın biterken kısmi seçim
        // kalan etiketleri sessizce basılmamış bırakıyordu. Kuyruk doluysa
        // karar operatörün, ve "bas" derse istisnasız HEPSİ basılır.
        //
        // Döngü bilinçli: baskı sürerken sohbetten yeni etiket gelebilir —
        // baskı bitince kuyruk hâlâ doluysa soru tazelenir, kapanış sırasında
        // gelen iş sessizce basılmamış kalmaz. Başarısız baskı da başarı
        // sayılmaz: yazıcı hata verirse yayın AÇIK kalır; operatör isterse
        // tekrar dener, isterse "basmadan bitir"i seçer.
        if (PrintQueue.Count == 0)
        {
            if (!_dialogs.Confirm("Yayını bitirmek istediğinden emin misin?", "Yayını Bitir"))
                return;
        }
        while (PrintQueue.Count > 0)
        {
            var choice = _dialogs.ConfirmYesNoCancel(
                $"Kuyrukta {PrintQueue.Count} basılmamış etiket var.\n\n" +
                "Evet: hepsini bas ve yayını bitir\n" +
                "Hayır: basmadan bitir (etiketler müşteri geçmişinde kalır)\n" +
                "İptal: yayına dön",
                "Yayını Bitir");
            if (choice is null) return;
            if (choice == false) break;   // basmadan bitir

            // Uçuştaki baskı varsa SONUCUNU tüket (R8-02A): sonucu atıp
            // körlemesine yeni baskı başlatmak, başarısızlıkta operatörün
            // istemediği örtük bir ikinci baskı denemesi; başarıda ise devam
            // sırasına göre bayat _printTask alanını görüp yanlış
            // "basılamadı" uyarısıyla yayını açık bırakmaktı.
            //
            // Uçuştaki iş YENİDEN BASKIYSA (Basılanlar, fiyat düzeltme) sonucu kuyruğun sonucu değil:
            // yalnız biter beklenir, sonra kuyruk basılır. Sonucunu kuyruğunki saymak, yeniden baskı
            // hatasında hiç denenmemiş kuyruk için "basılamadı" derdi, başarısında soruyu boşuna
            // yinelerdi.
            while (_printTask is { } other && !_printTaskIsQueue) await other;
            bool basildi;
            if (_printTask is { } inFlight)
            {
                basildi = await inFlight;
            }
            else
            {
                // Seçimi temizle ki baskı TÜM kuyruğu alsın (kısmi seçim tuzağı).
                SelectedQueueItems.Clear();
                basildi = await PrintGuardedAsync();
            }
            if (!basildi)
            {
                _dialogs.Show(
                    "Etiketler basılamadı; yayın açık bırakıldı. Yazıcıyı " +
                    "kontrol edip tekrar dene veya \"basmadan bitir\"i seç.",
                    "Yayını Bitir", DialogSeverity.Warning);
                return;
            }

            // §5.8: sunucu yokken başka bilgisayarın devredilmiş yayınının satırları basılmaz, kuyrukta kalır
            // (PrintCoreAsync). Kuyrukta yalnız onlar kaldıysa soru yinelenseydi "Evet" hiç bitmezdi: başarısız baskı
            // gibi yayın açık kalır. Sebep açılır pencerede değil satış şeridinde (#508): baskının "kuyrukta bekliyor"
            // notunun (sayısı ne olursa olsun) yerine yayının neden açık kaldığını da söyleyen metin geçer — şeritte tek
            // bildirim.
            var held = _editor.PrintHeldRows(PrintQueue.Select(r => r.Id).ToList());
            if (held.Count > 0 && PrintQueue.All(r => held.Contains(r.Id)))
            {
                ShowHeldNotice(Services.Sync.SalesCommandMessages.EndStreamHeld(held.Count), streamLeftOpen: true);
                return;
            }
        }

        _sessions.End(session.Id);
        // İzleyici sayıları yayına özeldir — bir sonraki yayında eski rakam
        // kalmasın diye sıfırla; gösterge de hemen gizlenir.
        _viewers?.Clear();
        ViewerCountVisible = false;
        UpdateStreamStatusLabel();
        UpdateGiveawayCanStart();
        // Yayın bitti: "Basılanlar" boşalır; o yayının listesi rapordan açılır (K6).
        ShowActiveSessionInPrintedTab();
        ForgetStreamPrice();
        // §5.8: yayın bitti. Kuyrukta bekletilen satır kalmadıysa (ör. bağlantı geldi, "basmadan bitir") bekletme notu
        // bayat — şeritten kalkar. Kaldıysa (bağlantı yokken "basmadan bitir") "Yayın açık bırakıldı" yanlış: yerine
        // "kuyrukta bekliyor" geçer.
        ClearStaleHeldNotice(streamEnded: true);

        // Yayın bitince rapor kendiliğinden açılır. Sayfa await EDİLMİYOR:
        // burası yayını bitiren akışın sonu, rapor kapanınca yapılacak iş
        // yok. Beklemek "Yayını Bitir" komutunu rapor kapanana kadar açık
        // tutardı.
        if (_pages is not null)
        {
            var reportVm = App.Host.Services.GetRequiredService<StreamReportViewModel>();
            _ = _pages.ShowAsync("stream-report", "Yayın Raporu",
                _ => Views.Pages.StreamReportPage.Create(reportVm, session.Id));
        }
    }

    /// <summary>
    /// Çekmece açıkken gelen ikinci çift-tık yok sayılsın diye. Tasarım
    /// "çekmece akışı keser" diyor, ama <c>DrawerHost</c> bilinçli olarak MODAL
    /// DEĞİL (operatör çekmece açıkken sohbeti okumaya devam edebilmeli).
    /// Kesme kuralını bu yüzden görsel bir perdeyle değil, burada uyguluyoruz.
    /// </summary>
    private bool _variantPickerOpen;

    /// <summary>Açık çekmecenin içeriği; testler akışı bunun üzerinden sürer.</summary>
    public VariantPickerViewModel? ActiveVariantPicker { get; private set; }

    public Task AddChatToQueueAsync(ChatMessageViewModel messageVm) => AddChatToQueueAsync(messageVm, null);

    private async Task AddChatToQueueAsync(ChatMessageViewModel messageVm, PendingComment? approved)
    {
        if (_variantPickerOpen) return;

        var session = _sessions.GetActive();
        ObserveSession(session?.Id);
        if (session is null)
        {
            _dialogs.Show("Önce yayın başlat.", "Aktif yayın yok");
            return;
        }
        if (_disposed || !CanWrite() || _priceUnavailable) return;
        if (!_priceOwner.Matches(ProductCard.SaleTarget, _approvalContext)
            || (_priceOwner.Source == PriceSource.Proposal && _pendingCodePrice is null))
        {
            InvalidateApprovals();
            ApplyCodePrice(resetIfMissing: true);
            WarnOrderTargetChanged();
            return;
        }

        // F2: kodun fiyat değişikliği onay bekliyor — o kod için etiket YAZILMAZ (kutudaki fiyat henüz kodun
        // fiyatı değil). Yorum adıyla söylenir; operatör onaylayınca yeniden tıklar. Önce şerit yeniden denetlenir:
        // kodun düzeltilebilir etiketi kalmadıysa (kabuğun görmediği bir yoldan kargoya verildi) soru bayattır —
        // kapanır, yazım kutudaki fiyatla sürer.
        if (_pendingCodePrice is not null) EvaluateCodePriceChange(operatorEdit: false);
        if (_priceUnavailable) return;
        if (_pendingCodePrice is not null)
        {
            if (!_codePriceBlockedItems.Contains(messageVm)) _codePriceBlockedItems.Add(messageVm);
            UpdateCodePriceBlocked();
            return;
        }

        // Satır içi: geçersiz/eksi fiyat kutunun altında yazılır, 0 TL satır içi sorulur
        // (sahip kararı K8 — pop-up yok).
        var parsed = PriceInput.Parse(ActivePriceText);
        if (!parsed.IsOk)
        {
            PriceError = parsed.Status == PriceInputStatus.Negative
                ? "Fiyat eksi olamaz."
                : "Geçerli bir fiyat gir (örn: 250 veya 99,50).";
            return;
        }
        var price = parsed.Value;
        var pending = approved ?? new PendingComment(messageVm, _approvalGeneration,
            CaptureApproval(session.Id, messageVm.Message.Text));
        var match = pending.Approval.Match;
        if (price == 0m && !_zeroPriceConfirmed)
        {
            if (!_zeroPricePending.Any(p => p.Message == messageVm)) _zeroPricePending.Add(pending);
            ZeroPricePrompt = ZeroPriceQuestion();
            return;
        }
        PriceError = null;

        // Bilinmeyen kod, izleyici ekseni olmayan ürün veya tek tam eşleşme.
        if (match is null || !match.NeedsPicker)
        {
            WriteOrders(pending, price, match?.Values ?? []);
            return;
        }

        if (_drawers is null) return;   // yalnız testte; bkz. alanın notu

        var picker = new VariantPickerViewModel(pending.Approval.Target.Resolution!, match);
        ActiveVariantPicker = picker;
        _pickerApproval = pending.Approval;
        _variantPickerOpen = true;
        try
        {
            var confirmed = await _drawers.ShowAsync(
                $"{picker.ProductLine} — {picker.AxisName}",
                d => Views.Drawers.VariantPickerDrawer.Create(d, picker));

            // Esc / Vazgeç → HİÇBİR sipariş yazılmaz (kabul kriteri 8).
            if (!confirmed) return;

            WriteOrders(pending, price, picker.SelectedValues);
        }
        finally
        {
            _variantPickerOpen = false;
            _pickerApproval = null;
            ActiveVariantPicker = null;
            RefreshQueuedCatalog();
            if (_refreshAfterPicker) RefreshActiveProduct();
        }
    }

    private void WarnOrderTargetChanged() =>
        _dialogs.Show("Yayın, ürün veya varyant değişti. Sipariş yazılmadı. Yorumu yeniden seç.",
            "Seçimi yenile", DialogSeverity.Warning);

    private void WriteOrders(PendingComment pending, decimal price, IReadOnlyList<string> selected)
    {
        var messageVm = pending.Message;
        var approval = pending.Approval;
        if (!ApprovalIsCurrent(pending.Generation, approval, selected, allOptions: price == 0))
        {
            WarnOrderTargetChanged();
            return;
        }
        IReadOnlyList<Label> labels;
        try
        {
            labels = _labels.AddSale(approval, messageVm.Message, price, selected);
        }
        catch (System.Data.Common.DbException ex)
        {
            _log.LogError(ex, "Sipariş etiketleri kaydedilemedi");
            _dialogs.Show("Sipariş yazılmadı. Veritabanını kontrol edip yeniden dene.",
                "Kayıt hatası", DialogSeverity.Warning);
            return;
        }
        if (labels.Count == 0)
        {
            InvalidateApprovals();
            Interlocked.Exchange(ref _catalogRefreshQueued, 0);
            RefreshActiveProduct();
            WarnOrderTargetChanged();
            return;
        }

        // Fiyat bu ürün için KULLANILDI: artık kodun bu yayındaki fiyatı (F1 — kaynağı etiketler). Sonraki
        // fiyatsız ürüne geçişte kutu kalırsa "önceki üründen kaldı" diye vurgulanır (K8).
        if (approval.Target.Code is not null)
        {
            RememberPrice(PriceSource.Session);
            IsPriceCarriedOver = false;
        }
        if (_zeroPriceDroppedItems.Remove(messageVm)) UpdateZeroPriceDropped();
        if (_codePriceBlockedItems.Remove(messageVm)) UpdateCodePriceBlocked();
        foreach (var label in labels)
            PrintQueue.Add(new LabelViewModel(label, messageVm.IsSenderBlacklisted));
    }

    /// <summary>
    /// Kartta açık ürünün etiketlerini bastırır. Çekmece
    /// <c>IDrawerService.ShowAsync(title, factory)</c> ile açılıyor —
    /// bütün diğer çekmecelerle aynı yol.
    ///
    /// <para>Ürün yoksa sessizce çıkar: düğme zaten yalnız çözülmüş kodda
    /// görünüyor, ama kod kutusu komut tetiklendikten sonra da temizlenebilir.</para>
    /// </summary>
    [RelayCommand]
    private async Task PrintLabelsAsync()
    {
        if (_drawers is null) return;   // yalnız testte; bkz. alanın notu
        if (ProductCard.Resolution is null) return;

        var vm = new BarcodeLabelViewModel();
        vm.Load(ProductCard.Resolution);

        await _drawers.ShowAsync("Etiket Bas",
            d => Views.Drawers.BarcodeLabelDrawer.Create(d, vm));
    }

    /// <summary>
    /// Activates backup-selection mode for a label: subsequent chat double-clicks
    /// will be routed to <see cref="AssignChatAsBackup"/> until ESC or assignment.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanWrite))]
    private void BeginAddBackup(LabelViewModel? labelVm)
    {
        if (labelVm is null) return;
        BackupTargetLabel = labelVm;
    }

    [RelayCommand]
    private void CancelBackupSelection() => BackupTargetLabel = null;

    /// <summary>
    /// Called from MainShellView's chat-activation handler when in backup mode.
    /// Returns true when the click was consumed as a backup assignment; the
    /// caller (View code-behind) should NOT fall through to AddChatToQueue.
    ///
    /// Creates a tentative-backup Label that goes straight into the print
    /// queue with the parent label's price + code; the operator clicks Yazdır
    /// to physically produce the spare sticker, which carries the Y stamp.
    ///
    /// <para>Yönlendiriciden geçer (spec 2026-10-13 §5.3 "Yedek seçimi"; W2-06): mod Off'ta ve yerel yayında bugünkü
    /// <see cref="LabelService.AddBackup"/>, bu çağrının içinde biter. Ebeveynin yayını devredilmişse
    /// <c>add-backup</c> komutu arka planda gider; tıklama yine hemen tüketilir ve yedek modu kapanır. Yanıtın satırı
    /// kuyruğa girer, ebeveynin sayacı artar; olmazsa satır içi şerit (<see cref="BackupProblem"/>), sonucu bilinmeyen
    /// komutta "Tekrar dene" aynı niyeti gönderir.</para>
    /// </summary>
    public bool TryAssignChatAsBackup(ChatMessageViewModel messageVm)
    {
        if (BackupTargetLabel is null) return false;

        var target = BackupTargetLabel;
        var message = messageVm.Message;
        // Görünen ad burada VERİDİR (yedeğin etiketine ve müşterisine yazılır), gösterim değil: adı gelmeyen
        // mesajda kullanıcı adı kopyalanır, ama YouTube kanal kimliği görünen ad diye yazılmaz — yazılsaydı
        // gösterim kuralı (CustomerIdentity.NameOf) onu gerçek ad sanıp ekrana ve kâğıda basardı.
        var backupDisplayName = message.DisplayName
            ?? (CustomerIdentity.IsYouTubeChannelId(message.Platform, message.Username) ? "" : message.Username);
        var request = new Services.Sales.SalesBackupRequest(
            target.Id, message.Platform, message.Username, backupDisplayName, message.Text);
        // Aynı kişi aynı ebeveyne yeniden seçildiyse sonucu bilinmeyen önceki niyet aynen gider (aynı newOrderId).
        var resend = _backupRetry is { } pending && ReferenceEquals(pending.Target, target) && pending.Request == request
            ? pending.Intent
            : null;
        BackupAssignment = AssignBackupAsync(target, request, messageVm.IsSenderBlacklisted, resend);
        // Yerel yol yukarıdaki çağrıda bitti; komut sürüyorsa yedek modu yine şimdi kapanır.
        if (ReferenceEquals(BackupTargetLabel, target)) BackupTargetLabel = null;
        return true;
    }

    /// <summary>Son yedek atamasının işi (yerel yolda tamamlanmış gelir); testler bekler.</summary>
    internal Task BackupAssignment { get; private set; } = Task.CompletedTask;

    /// <summary>Yedek eklenemedi (komut yolu): satır içi şerit; null = kapalı. Pop-up yok.</summary>
    [ObservableProperty] private string? _backupProblem;

    /// <summary>Şeritteki "Tekrar dene": sonucu bilinmeyen komutun niyeti duruyor.</summary>
    [ObservableProperty] private bool _canRetryBackup;

    /// <summary>Sonucu bilinmeyen <c>add-backup</c>: hedef satır, istek ve aynen yeniden gönderilecek niyet.</summary>
    private sealed record BackupRetry(
        LabelViewModel Target, Services.Sales.SalesBackupRequest Request, bool Blacklisted,
        Services.Sync.SalesCommandIntent Intent);

    private BackupRetry? _backupRetry;

    /// <summary>
    /// Yedeği yönlendiriciden ekler. Yerel yol eşzamanlı biter (bugünkü sıra: kuyruk satırı, sayaç); yerel hatası
    /// bugünkü gibi bildirilir. Komut yolunun sonucu satır içi şeride düşer.
    /// </summary>
    private async Task AssignBackupAsync(
        LabelViewModel target, Services.Sales.SalesBackupRequest request, bool blacklisted,
        Services.Sync.SalesCommandIntent? resend)
    {
        Services.Sales.SalesBackupResult result;
        try
        {
            result = await _editor.AddBackupAsync(request, resend);
        }
        catch (Exception ex)
        {
            _dialogs.Show($"Yedek eklenemedi: {ex.Message}",
                "Hata", DialogSeverity.Warning);
            return;
        }

        if (result.Backup is { } backup)
        {
            // Reflect the new tentative row in the queue UI (same pattern as
            // AddChatToQueue) so the operator can hit Yazdır immediately.
            PrintQueue.Add(new LabelViewModel(backup, blacklisted));

            // Bump the parent's chip in-place — avoids a full queue requery.
            target.BackupCount++;
            if (_backupRetry is not null && ReferenceEquals(_backupRetry.Target, target)
                && _backupRetry.Request == request)
                DismissBackupProblem();
            return;
        }

        if (result.AddedRemotely)
        {
            target.BackupCount++;
            _backupRetry = null;
            CanRetryBackup = false;
            BackupProblem = Services.Sync.SalesCommandMessages.BackupAddedRemotely;
            return;
        }

        _backupRetry = result.Resend is { } intent ? new BackupRetry(target, request, blacklisted, intent) : null;
        CanRetryBackup = _backupRetry is not null;
        var problem = result.Problem ?? Services.Sync.SalesCommandMessages.Failed;
        BackupProblem = _backupRetry is not null
            ? Services.Sync.SalesCommandMessages.BackupUnknown(problem)    // uygulanmış olabilir: "eklenemedi" denmez
            : Services.Sync.SalesCommandMessages.BackupFailed(problem);
    }

    /// <summary>"Tekrar dene": sonucu bilinmeyen <c>add-backup</c>'ı aynı <c>CommandId</c> ve <c>newOrderId</c> ile
    /// yeniden gönderir; sunucu ikinci kez eklemez.</summary>
    [RelayCommand]
    private Task RetryBackupAsync()
    {
        if (_backupRetry is not { } retry) return Task.CompletedTask;
        BackupProblem = null;
        CanRetryBackup = false;
        BackupAssignment = AssignBackupAsync(retry.Target, retry.Request, retry.Blacklisted, retry.Intent);
        return BackupAssignment;
    }

    [RelayCommand]
    private void DismissBackupProblem()
    {
        _backupRetry = null;
        CanRetryBackup = false;
        BackupProblem = null;
    }

    // F06 (denetim 2026-09-09): kuyruktan çıkarma fiziksel DELETE yapıyordu.
    // Satır sunucuya bir kez push edildiyse silmek mezar taşını da yok eder:
    // sunucu kopyası ömür boyu aktif satış olarak kalır, stok geri gelmez.
    // Cancel(soft-delete) satırı yerinde bırakır, SyncedAt/StockSyncedAt'i
    // düşürür → iptal sunucuya gider, StockLedgerReconciler stoğu iade eder.
    /// <summary>R7-04 Soru B: iptal edilecek kümenin uçuştaki baskı
    /// snapshot'ıyla kesişimi. Baskı uçuştayken iptal DB'de kazanır
    /// (ekonomik etki geri alınır) ama fiziksel kağıt engellenemez —
    /// operatöre kilitleme yerine açık uyarı veriyoruz. "Şu an yazıcıda"
    /// DENMEZ: bayrak kağıdın fiziksel durumunu değil uygulamanın baskı
    /// çağrısını izler, spooler çağrı döndükten sonra da çıktı verebilir.</summary>
    private int CountInFlight(System.Collections.Generic.IEnumerable<LabelViewModel> toCancel)
        => _printInFlightIds is null ? 0 : toCancel.Count(vm => _printInFlightIds.Contains(vm.Id));

    private static string InFlightWarning(int count)
        => $"\n\nİptal edeceğin etiketlerden {count} tanesi devam eden baskı işinde. " +
           "İptal işlemi yazıcıyı durdurmaz; bu etiketlerden çıkan veya " +
           "sonradan çıkacak kağıtları imha et.";

    /// <summary>"Basılanlar" açıkken kuyruğun seçimi görünmüyor: alttaki yuvadaki "Seçilenleri Sil" (ve Delete
    /// kısayolu) onu sessizce iptal ederdi — uçuşta etiket yoksa onay da sorulmuyor. Düğme o sekmede
    /// devre dışı.</summary>
    private bool CanRemoveSelectedFromQueue() => CanWrite() && !IsPrintedTabActive;

    [RelayCommand(CanExecute = nameof(CanRemoveSelectedFromQueue))]
    private async Task RemoveSelectedFromQueue()
    {
        if (IsPrintedTabActive || SelectedQueueItems.Count == 0) return;

        // Kesişim yoksa eskisi gibi onaysız (hızlı akış bozulmasın). Yayın dışı listesinden alınmış satır iptal edilmez
        // (m1), onaya ve uçuş uyarısına girmez.
        var back = OffBroadcastQueuedAmong(SelectedQueueItems.Select(vm => vm.Id));
        var toCancel = SelectedQueueItems.Where(vm => !back.Contains(vm.Id)).ToList();
        var inFlight = CountInFlight(toCancel);
        if (inFlight > 0 && !_dialogs.Confirm(
            $"Seçili {toCancel.Count} etiket iptal edilecek." +
            InFlightWarning(inFlight) + "\n\nDevam edilsin mi?",
            "Kuyruktan Çıkar"))
            return;

        await CancelQueueRowsAsync(SelectedQueueItems.Select(vm => vm.Id).ToList());
    }

    [RelayCommand(CanExecute = nameof(CanWrite))]
    private async Task ClearQueue()
    {
        if (PrintQueue.Count == 0) return;

        // R7-04 Soru B: baskı uçuştaysa kağıt-imha uyarısı; bkz. CountInFlight.
        // "Silinecek" değil "iptal edilecek" — F06'dan beri gerçek işlem
        // soft-cancel, metin işlemi doğru anlatmalı. Yayın dışı listesinden alınmış satır iptal edilmez, listeye döner
        // (m1): iptal edilecek satır yoksa onay sorulmaz.
        var back = OffBroadcastQueuedAmong(PrintQueue.Select(i => i.Id));
        var toCancel = PrintQueue.Where(i => !back.Contains(i.Id)).ToList();
        if (toCancel.Count > 0)
        {
            var msg = back.Count == 0
                ? $"Kuyruktaki {toCancel.Count} etiket iptal edilecek. Emin misin?"
                : $"Kuyruktaki {toCancel.Count} etiket iptal edilecek; yayın dışı listesinden alınan {back.Count} etiket "
                  + "listeye döner. Emin misin?";
            var inFlight = CountInFlight(toCancel);
            if (inFlight > 0) msg += InFlightWarning(inFlight);
            if (!_dialogs.Confirm(msg, "Hepsini Temizle")) return;
        }

        await CancelQueueRowsAsync(PrintQueue.Select(i => i.Id).ToList());
    }

    /// <summary>
    /// Kuyruktan çıkarmanın çekirdeği (spec 2026-10-13 §5.3 "Kuyruktan çıkar", "Kuyruğu temizle"; §5.5): iptal
    /// yönlendiriciden geçer. Mod Off'ta bugünkü <see cref="LabelService.Cancel"/> — eşzamanlı biter, ağ yok. Mod On'da
    /// canlı yayının etiketleri yerelde, devredilmiş kendi yayınının kalıntıları komutla ya da (çevrimdışı, komut ucu
    /// yok) bekleyen komutla; ikisi de kuyruktan çıkar (bekleyen komutun etiketi örtülü). Uygulanamayanlar kuyrukta kalır,
    /// sebebi satış şeridinde (pop-up yok). Yayın dışı listesinden alınmış satırlar iptal edilmez, yalnız kuyruktan çıkıp
    /// listeye döner (PM kararı, m1): yayın dışı satışın iptali müşteri kartındadır.
    /// </summary>
    private async Task CancelQueueRowsAsync(System.Collections.Generic.IReadOnlyList<string> ids)
    {
        var back = OffBroadcastQueuedAmong(ids);
        ReturnOffBroadcastRows(back);
        var result = await _editor.CancelQueueAsync(
            ids.Where(id => !back.Contains(id)).ToList(), CancelReasonCodes.QueueRemoved);
        RemoveQueueRows(result.Applied.Concat(result.PendingLabelIds).ToHashSet(StringComparer.Ordinal));
        // Uygulanamayan satır kuyrukta kalır ama seçimden çıkar (bugünkü gibi seçim boşalır).
        var asked = ids.ToHashSet(StringComparer.Ordinal);
        for (var i = SelectedQueueItems.Count - 1; i >= 0; i--)
            if (asked.Contains(SelectedQueueItems[i].Id)) SelectedQueueItems.RemoveAt(i);
        AfterLabelsCancelled();
        RefreshOffBroadcastLabels();   // W04: listeye dönen yayın dışı satır açık listede yeniden seçilebilir
        var notes = result.NoticeTexts.ToList();
        if (result.ProblemText is { } problem) notes.Insert(0, problem);
        // G18: kuyruktan çıkan (ya da bekleyen komuta giren) sipariş kargolanmış dosyadaysa fiziksel iade uyarısı.
        if (Services.Sales.ShippedCancelNotice.For(_labelRepo, result) is { } shipped) notes.Add(shipped);
        if (notes.Count > 0) ShowSalesNotice([], notes);
        // §5.8: bekletilen satır kuyruktan çıktıysa (ör. bağlantı geldi, "Kuyruğu temizle") "kuyrukta bekliyor" notu
        // bayat — şeritten kalkar. Bekletilen satır kuyrukta kaldıysa (çevrimdışı iptali uygulanamadı) not kalır.
        ClearStaleHeldNotice();
    }

    /// <summary>R7-04: PrintCommand yalnız KENDİ tekrarını engelliyor.
    /// EndStream bu metodu doğrudan çağırdığı için komutun koruması devreye
    /// girmiyor, yazıcı aynı snapshot'ı ikinci kez alıyordu. Görev referansı
    /// metodun kendisinde: hangi kapıdan gelinirse gelinsin uçuştaki baskı
    /// sahibi. EndStream de bu referansı bekleyerek "baskı sürerken kapandı"
    /// yarışını kapatıyor.</summary>
    private Task<bool>? _printTask;

    /// <summary>Uçuştaki baskının etiket kimlikleri — ClearQueue/
    /// RemoveSelected onay metnindeki "baskı işinde" sayısı bu kümeyle
    /// kesişimden hesaplanır. Baskı yokken null.</summary>
    private System.Collections.Generic.IReadOnlySet<string>? _printInFlightIds;

    /// <summary>Uçuştaki iş kuyruk baskısı mı (<see cref="PrintGuardedAsync"/>) — değilse yeniden baskı.
    /// EndStream yalnız kuyruk baskısının sonucunu kuyruğun sonucu sayar.</summary>
    private bool _printTaskIsQueue;

    /// <summary>Yazdır yalnız yazıcı boşken: yeniden baskı da aynı kapıyı tutar (<see cref="RunPrinterJobAsync"/>).
    /// Düğme etkin kalsaydı yeniden baskı sürerken tıklama sessizce hiçbir şey yapmazdı — ne baskı ne
    /// mesaj, yeni etiketler kuyrukta kalırdı. Kapı açılıp kapandıkça bildirilir.</summary>
    private bool CanPrint() => CanWrite() && _printTask is null;

    [RelayCommand(CanExecute = nameof(CanPrint))]
    private Task Print() => PrintGuardedAsync();

    /// <summary>true = basılacak iş kalmadı (başarıyla basıldı ya da kuyruk
    /// boştu); false = basılamadı (başka baskı sürüyor ya da yazıcı hatası).
    /// EndStream bu sonuca bakarak yayını açık bırakır.
    ///
    /// R8-02A: <see cref="_printTask"/> çekirdek görev DEĞİL, tüm yaşam
    /// döngüsünü temsil eden kapı. Çekirdek görevi yayınlamak yetmiyordu:
    /// görevin tamamlanması ile finally'nin alanı temizlemesi aynı olay
    /// değil, ve Dispatcher üzerinde EndStream'in devamı temizlikten ÖNCE
    /// koşup dolu alanı görebiliyordu (üç bağımsız STA deneyinde başarılı
    /// baskıya rağmen "basılamadı; yayın açık bırakıldı"). Kapı ancak
    /// temizlikten SONRA tamamlandığı için bekleyen hiçbir devam bayat alan
    /// göremez — devam sırasına bağımlılık kalmadı.</summary>
    private async Task<bool> PrintGuardedAsync()
    {
        if (_printTask is not null) return false;

        var snapshot = SelectedQueueItems.Count > 0
            ? SelectedQueueItems.ToList()
            : PrintQueue.ToList();
        if (snapshot.Count == 0) return true;

        return await RunPrinterJobAsync(snapshot.Select(vm => vm.Id).ToHashSet(),
            async () =>
            {
                var ok = await PrintCoreAsync(snapshot);
                // §5.8: bekletilen satır basıldıysa "kuyrukta bekliyor" notu bayat — kapı kapanmadan şeritten kalkar,
                // uçuştaki baskıyı bekleyen EndStream de güncel şeridi görür. Seçimle basıldıysa notun sayısı (kâğıdın
                // bekletilenleri) kuyruktaki bekletilen satırların sayısına döner.
                ClearStaleHeldNotice();
                return ok;
            }, isQueue: true);
    }

    /// <summary>Yazıcıya giden HER iş (kuyruk baskısı, yeniden baskı) bu kapıdan geçer: aynı anda tek iş,
    /// uçuştaki etiketler <see cref="_printInFlightIds"/>'te (iptal uyarısı, fiyat düzeltme reddi), EndStream
    /// <see cref="_printTask"/>'ı bekler. Kapı R8-02A sırasıyla kapanır: önce alanlar, en son görev.
    /// Başka iş sürüyorsa false.</summary>
    private async Task<bool> RunPrinterJobAsync(
        System.Collections.Generic.IReadOnlySet<string> ids, Func<Task<bool>> job, bool isQueue)
    {
        if (_printTask is not null) return false;

        var gate = new System.Threading.Tasks.TaskCompletionSource<bool>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        _printInFlightIds = ids;
        _printTaskIsQueue = isQueue;
        _printTask = gate.Task;
        var ok = false;
        try
        {
            NotifyPrintGateChanged();
            ok = await job();
            return ok;
        }
        finally
        {
            // Sıra önemli: önce alanlar temizlenir, kapı EN SON kapanır — bildirim patlasa bile.
            _printTask = null;
            _printInFlightIds = null;
            try { NotifyPrintGateChanged(); }
            finally { gate.TrySetResult(ok); }
        }
    }

    /// <summary>Yazdır'ın etkinliği kapıyla değişir (<see cref="CanPrint"/>). Kapının kapanışı işin
    /// devamında koşar; o devam VM'in iş parçacığında olmayabilir (bağlı düğme yabancı iş parçacığından
    /// gelen bildirimde patlar) — bildirim VM'in dispatcher'ına taşınır.</summary>
    private void NotifyPrintGateChanged()
    {
        if (_dispatcher.CheckAccess()) PrintCommand.NotifyCanExecuteChanged();
        else _dispatcher.BeginInvoke(() => PrintCommand.NotifyCanExecuteChanged());
    }

    /// <summary>Baskıdan hemen önceki satış akışı turunun en çok süresi (spec 2026-10-13 §5.6-2).</summary>
    internal static readonly TimeSpan PrintRefreshBudget = TimeSpan.FromSeconds(3);

    private async Task<bool> PrintCoreAsync(System.Collections.Generic.List<LabelViewModel> snapshot)
    {
        // §5.6-1: kâğıt ekrandaki kopyadan değil, veritabanındaki güncel satırdan basılır. Kopya bayat
        // olabilir: satır VM'e haber verilmeden başka bir yoldan (müşteri detayı, Basılanlar, başka
        // bilgisayarın komutu) iptal edilmiş, basılmış ya da fiyatı düzeltilmiş olabilir. Bekleyen komut
        // örtüsündeki kalıntı (§5.5: çevrimdışı iptal ya da kâğıdı basılmış) da düşer. Tek birincil anahtar
        // SELECT'i; verilen sıra korunur, kâğıt sırası değişmez.
        var ids = snapshot.Select(vm => vm.Id).ToList();
        var labels = _labelRepo.GetPrintableByIds(ids).ToList();

        // §5.6-2: mod On'da, çevrimiçiyken ve kâğıtta devredilmiş yayının satırı varsa önce en çok 3 sn'lik bir akış
        // turu (başka bilgisayarda az önce iptal edilen kalıntı basılmasın), sonra yeniden okuma. Mod Off'ta (bugün her
        // lisans) ve yalnız canlı yayının satırlarında tur yok, bekleme yok.
        if (_salesPull is not null && labels.Count > 0
            && _editor.Route(labels.Select(l => l.Id).ToList()).Any(d => d.Route == Services.Sales.SalesEditRoute.Command))
        {
            await _salesPull.RefreshAsync(PrintRefreshBudget);
            labels = _labelRepo.GetPrintableByIds(ids).ToList();
        }
        var current = labels.ToDictionary(l => l.Id, StringComparer.Ordinal);

        // Yok, iptal edilmiş, basılmış ya da bekleyen komut örtüsündeki satır kâğıda gitmez ve kuyruktan düşer
        // (kimlikle, R8-02B). Kuyrukta kalsaydı EndStream "kuyrukta N etiket var" sorusunu boşuna yinelerdi.
        var dropped = ids.Where(id => !current.ContainsKey(id)).ToHashSet(StringComparer.Ordinal);
        if (dropped.Count > 0)
        {
            RemoveQueueRows(dropped);
            _log.LogInformation(
                "Baskıdan önce yeniden okuma: {Dropped} kuyruk satırı kâğıda gitmedi (iptal edilmiş, basılmış, bekleyen komutta ya da yok)",
                dropped.Count);
        }
        // Kalanların kopyası tazelenir: ekrandaki fiyat ve ad kâğıttakiyle aynı olsun.
        foreach (var vm in PrintQueue)
            if (current.TryGetValue(vm.Id, out var updated)) vm.Replace(updated);

        // §5.8, sahip kararı Y11: başka bilgisayarın devredilmiş yayınının satırı (ör. add-backup ile eklenmiş yedek)
        // sunucu kullanılamıyorken basılmaz — örtü yalnız bu bilgisayarda olurdu, yayının sahibi aynı satırı kalıntı
        // teklifinden basabilirdi (çift kâğıt, risk 18). Kuyrukta kalır, sebep şeritte; bağlantı gelince basılır.
        // Kendi canlı yayınının ve kendi önceki yayınlarının satırları her durumda basılır.
        var held = _editor.PrintHeldRows(labels.Select(l => l.Id).ToList());
        if (held.Count > 0)
        {
            labels = labels.Where(l => !held.Contains(l.Id)).ToList();
            ShowHeldNotice(Services.Sync.SalesCommandMessages.PrintHeld(held.Count));
            _log.LogInformation("Kuyruk baskısı: {Held} başka bilgisayarın etiketi sunucu kullanılamadığı için basılmadı",
                held.Count);
        }

        // Basılacak iş kalmadı: yazıcı çağrılmaz, başarı döner — EndStream kapanabilir.
        if (labels.Count == 0)
        {
            SelectedQueueItems.Clear();
            return true;
        }

        // Kargo PR F: customer'ı RecipientPaysActive olan label'ların id'lerini
        // toplayıp print pass'a geçir → etikette "ALICI ÖDEMELİ" kırmızı yazı.
        // Distinct customerId üzerinden 1 lookup query (büyük queue'larda
        // N+1 önlemi).
        var recipientPaysIds = ComputeRecipientPaysLabelIds(labels);

        // UI freeze fix (2026-05-13): _printer.Print() System.Drawing.Printing
        // PrintDocument.Print()'i sync çağırıyor → printer driver/spooler
        // asılırsa UI thread süresiz block olur. Task.Run ile background'a al.
        // Süre LabelPrinter kendi log'unda görünür; burada sadece hata
        // gösteren uyarı.
        try
        {
            await Task.Run(() => _printer.Print(labels, recipientPaysIds));
        }
        catch (Exception ex)
        {
            _dialogs.Show(
                $"Etiket yazdırma başarısız: {ex.Message}\n\n" +
                "Yazıcı bağlantısını kontrol et veya Ayarlar > Yazıcı'dan farklı bir yazıcı seç.",
                "Yazdırma Hatası", DialogSeverity.Warning);
            return false;
        }

        // §5.6-4: kâğıt sırasıyla işaretleme yönlendiriciden geçer. Mod Off'ta bugünkü
        // LabelService.MarkPrintedAndRecord — eşzamanlı biter, ağ yok. Mod On'da tek basış kimliği: yerel satırlar
        // yerelde, devredilmiş yayınların satırları (kendi kalıntısı ve başka bilgisayarınki, Y11) bekleyen mark-printed
        // komutuyla — çevrimiçiyse hemen gönderilir, sonucu bilinmezse tur aynı kimlikle yineler.
        // Sunucunun cancelled[]/alreadyPrinted[]'i "kâğıtları imha et" (§5.6-5), işlenemeyen satır uyarı.
        var mark = await _editor.MarkPrintedAsync(labels.Select(l => l.Id).ToList());
        if (mark.DiscardLabelIds.Count > 0 || mark.Notices.Count > 0)
            ShowSalesNotice(mark.DiscardLabelIds, mark.Notices, mark.AlreadyPrintedLabelIds);

        // Sadece yazdırılanları kuyruktan kaldır (smart mode'da kalan
        // seçimsizler korunur). R8-02B: uzlaştırma referansla değil ETİKET
        // KİMLİĞİYLE — "basmadan bitir" + yeni yayına taşıma aynı etiketi
        // YENİ bir VM nesnesi olarak kuyruğa koyar; referans eşitliği o
        // klonu görmez, basılmış etiket kuyrukta hayalet kalır ve ikinci
        // kez yazıcıya giderdi.
        RemoveQueueRows(labels.Select(l => l.Id).ToHashSet(StringComparer.Ordinal));
        SelectedQueueItems.Clear();
        // Basılan etiketler "Basılanlar"a düştü (yeni basış grubu en üstte).
        RefreshPrintedLabels();
        // W04: basılan yayın dışı satır (komut yanıtıyla yazıldı) sayaçtan ve listeden düşer.
        RefreshOffBroadcastLabels();
        return true;
    }

    /// <summary>Verilen kimlikli satırları kuyruktan ve seçimden çıkarır — referansla değil kimlikle
    /// (R8-02B: taşınmış klon da çıkar).</summary>
    private void RemoveQueueRows(System.Collections.Generic.IReadOnlySet<string> ids)
    {
        for (var i = PrintQueue.Count - 1; i >= 0; i--)
            if (ids.Contains(PrintQueue[i].Id))
                PrintQueue.RemoveAt(i);
        for (var i = SelectedQueueItems.Count - 1; i >= 0; i--)
            if (ids.Contains(SelectedQueueItems[i].Id))
                SelectedQueueItems.RemoveAt(i);
    }

    /// <summary>Kargo PR F: print'lenecek label'lar arasında müşterisi
    /// alıcı ödemeli olanları seç. Karar KİŞİ düzeyinde (sahip kararı 1,
    /// 2026-10-10): kişinin üyelerinden HERHANGİ birinde bayrak açıksa bütün
    /// satırlarının etiketi "ALICI ÖDEMELİ" basılır — ödeme mesajı
    /// (<see cref="OrderDeck.Core.Customers.PaymentPerson.RecipientPaysActive"/>)
    /// aynı kişiden kargo ücreti istemiyor; satır başına okunsaydı bayraksız
    /// satırın paketi gönderici ödemeli çıkar, ücreti kimse ödemezdi.
    /// Kişi her customerId için bir kez okunur (distinct over snapshot).</summary>
    private System.Collections.Generic.IReadOnlySet<string> ComputeRecipientPaysLabelIds(
        System.Collections.Generic.IReadOnlyList<OrderDeck.Core.Sales.Label> labels)
    {
        var recipientCustomers = new System.Collections.Generic.HashSet<string>();
        foreach (var customerId in labels.Select(l => l.CustomerId).Distinct())
        {
            if (_customerRepo.GetPaymentPerson(customerId).RecipientPaysActive)
                recipientCustomers.Add(customerId);
        }
        return labels
            .Where(l => recipientCustomers.Contains(l.CustomerId))
            .Select(l => l.Id)
            .ToHashSet();
    }

    [RelayCommand] private async Task OpenSettingsAsync()
    {
        if (_pages is null) return;   // yalnız testte
        var vm = App.Host.Services.GetRequiredService<SettingsViewModel>();
        await _pages.ShowAsync("settings", "Ayarlar",
            p => Views.Pages.SettingsPage.Create(p, vm));
        RefreshHighlights();
    }

    // Aşağıdaki üç komut Faz 3'te pencereden sayfaya geçti. Toolkit
    // "Async" ekini attığı için üretilen komut adları DEĞİŞMEDİ
    // (OpenStreamHistoryCommand …) — ShellSidebar bağlamaları ve
    // ShortcutBinder eşlemeleri olduğu gibi çalışıyor.
    [RelayCommand] private async Task OpenStreamHistoryAsync()
    {
        if (_pages is null) return;   // yalnız testte
        var vm = App.Host.Services.GetRequiredService<StreamHistoryViewModel>();
        await _pages.ShowAsync("history", "Yayın Geçmişi",
            _ => Views.Pages.StreamHistoryPage.Create(vm));
    }

    /// <summary>Dönem raporu: tek yayına değil takvim aralığına bakan,
    /// muhasebeye fatura listesi çıkaran ayrı sayfa.</summary>
    [RelayCommand] private async Task OpenPeriodReportAsync()
    {
        if (_pages is null) return;   // yalnız testte
        var vm = App.Host.Services.GetRequiredService<PeriodReportViewModel>();
        await _pages.ShowAsync("period-report", "Dönem Raporu",
            _ => Views.Pages.PeriodReportPage.Create(vm));
    }

    [RelayCommand] private async Task OpenBlacklistAsync()
    {
        if (_pages is null) return;   // yalnız testte
        var vm = App.Host.Services.GetRequiredService<BlacklistViewModel>();
        await _pages.ShowAsync("blacklist", "Kara Liste",
            _ => Views.Pages.BlacklistPage.Create(vm));
        RefreshHighlights();
    }

    // Bu iki sayfada yükleme AÇMADAN ÖNCE başlıyor. Pencere sürümünde
    // görünümün kendi Open() metodu yapıyordu ("yükle, sonra ShowDialog");
    // sayfada o metot yok, çünkü açma sorumluluğu görünümde değil burada.
    [RelayCommand] private async Task OpenSupportRequestsAsync()
    {
        if (_pages is null) return;   // yalnız testte
        var vm = App.Host.Services.GetRequiredService<SupportRequestsViewModel>();
        _ = vm.LoadAsync();
        await _pages.ShowAsync("support-requests", "Destek Talepleri",
            _ => Views.Pages.SupportRequestsPage.Create(vm));
    }

    [RelayCommand] private async Task OpenBulkSmsAsync()
    {
        // İYS onayı tamamlandı (2026-06-16, test SMS code 00) → toplu SMS açık.
        if (_pages is null) return;   // yalnız testte
        var vm = App.Host.Services.GetRequiredService<BulkSmsViewModel>();
        _ = vm.LoadAsync();
        await _pages.ShowAsync("bulk-sms", "Toplu SMS",
            _ => Views.Pages.BulkSmsPage.Create(vm));
    }

    // Faz 2b: modal pencere yerine çekmece (spec §6). Komut async oldu —
    // çekmece BLOKLAMAZ, kapanışı beklenir. Üretilen komut adı değişmiyor
    // (toolkit "Async" ekini atıyor), yani ShellTopBar ve ShortcutBinder'daki
    // StartGiveawayCommand bağları olduğu gibi kaldı.
    [RelayCommand(CanExecute = nameof(CanWrite))]
    private async Task StartGiveawayAsync()
    {
        var session = _sessions.GetActive();
        if (session is null)
        {
            await _dialogs.ShowAsync("Önce yayın başlat.", "Aktif yayın yok");
            return;
        }
        if (IsGiveawayActive) return;
        if (_drawers is null) return;   // yalnız testte; bkz. alanın notu

        // Form örneğini dışarıda tutuyoruz: sonuç eskiden dlg.ViewModel'den
        // okunuyordu, çekmecede karşılığı bu. Çekmece sonucu taşımıyor,
        // yalnız "onaylandı mı" bilgisini veriyor.
        Views.Drawers.GiveawayDrawer? form = null;
        var confirmed = await _drawers.ShowAsync(
            "Yeni Çekiliş",
            d => form = Views.Drawers.GiveawayDrawer.Create(
                            d, _settingsStore.Load(), _animationCatalogClient));

        if (!confirmed || form is null) return;

        var vm = form.ViewModel;
        var animationId = vm.SelectedAnimationId ?? _settingsStore.Load().GiveawayAnimation.DefaultId;
        var g = _giveaways.Start(
            sessionId: session.Id,
            keyword: vm.Keyword.Trim(),
            durationSeconds: vm.SelectedDuration.Seconds,
            winnerCount: vm.WinnerCount,
            platformFilter: vm.SelectedPlatform.Filter,
            preventRewinning: vm.PreventRewinning,
            animationId: animationId);

        _activeGiveawayId = g.Id;
        _activeGiveawayKeyword = g.Keyword;
        IsGiveawayActive = true;
        UpdateGiveawayCanStart();
        Banner.StartTracking(g);
    }

    // Çekiliş çekilince her kazanan için otomatik "kazanan etiketi" basar:
    // üst satır = kazanan adı, alt satır = çekiliş kodu (keyword) + "HEDİYE".
    // Satış DEĞİL → LabelService'e kaydedilmez, doğrudan yazıcıya gider
    // (ciro/kuyruk/sync etkilenmez). Yazdırma UI'yi dondurmasın diye Task.Run.
    private void OnGiveawayWinnersDrawn(GiveawayWinnersDrawnEvent e)
    {
        if (e.Winners.Count == 0) return;
        var keyword = _activeGiveawayKeyword ?? string.Empty;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var labels = e.Winners.Select(w => new Label(
            Id: Guid.NewGuid().ToString("N"),
            SessionId: string.Empty,
            CustomerId: string.Empty,
            Platform: w.Platform,
            Username: w.Username,
            MessageText: keyword,
            Code: null,
            Price: 0m,
            AddedAt: now,
            PrintedAt: now,
            DisplayName: w.DisplayName)).ToList();

        _ = Task.Run(() =>
        {
            try { _printer.PrintGiftLabels(labels); }
            catch { /* best-effort: yazıcı hatası çekiliş akışını bozmasın */ }
        });
    }

    [RelayCommand(CanExecute = nameof(CanWrite))]
    private void DrawGiveawayNow()
    {
        if (_activeGiveawayId is null) return;

        try
        {
            _giveaways.Draw(_activeGiveawayId);
        }
        catch (OrderDeck.Core.Sales.GiveawayHasNoParticipantsException ex)
        {
            // Empty draw — used to silently broadcast a winners-empty event,
            // which animated a blank wheel for ~10s and confused operators
            // ("did the draw fire?"). Now: explicit notice + leave the
            // giveaway active so the operator can either wait for entries
            // or cancel it deliberately.
            _dialogs.Show(
                $"'{ex.Keyword}' anahtar kelimesiyle hiç katılımcı yok.\n\n" +
                "Çekiliş hâlâ açık — biraz daha bekleyebilir veya iptal edebilirsin.",
                "Çekiliş — Katılımcı Yok");
            return;
        }
        Banner.StopTracking();
        _activeGiveawayId = null;
        IsGiveawayActive = false;
        UpdateGiveawayCanStart();
    }

    [RelayCommand(CanExecute = nameof(CanWrite))]
    private void CancelGiveaway()
    {
        if (_activeGiveawayId is null) return;
        if (!_dialogs.Confirm("Çekiliş iptal edilecek. Emin misin?",
            "Çekilişi İptal")) return;

        _giveaways.Cancel(_activeGiveawayId);
        Banner.StopTracking();
        _activeGiveawayId = null;
        IsGiveawayActive = false;
        UpdateGiveawayCanStart();
    }

    /// <summary>
    /// Right-click → "YouTube'da mesajı sil". The chat message id our official
    /// ingestor stores in <c>ChatMessage.ExternalId</c> is the same one
    /// YouTube's API expects for <c>liveChatMessages.delete</c>, so we pass
    /// it through unchanged.
    /// </summary>
    [RelayCommand]
    private async Task DeleteYouTubeMessage(ChatMessageViewModel? msg)
    {
        if (msg is null || _youTubeModeration is null) return;
        if (!string.Equals(msg.Platform, "youtube", StringComparison.OrdinalIgnoreCase)) return;

        var messageId = msg.Message.ExternalId;
        if (string.IsNullOrEmpty(messageId))
        {
            _dialogs.Show(
                "Bu mesaj YouTube üzerinden gelmedi (orijinal ID yok), silinemez.",
                "YouTube moderasyon");
            return;
        }

        try
        {
            await _youTubeModeration.DeleteMessageAsync(messageId).ConfigureAwait(true);
        }
        catch (ModerationException ex)
        {
            _dialogs.Show(ex.Message, "YouTube moderasyon", DialogSeverity.Warning);
        }
        catch (Exception ex)
        {
            _dialogs.Show($"Beklenmeyen hata: {ex.Message}", "YouTube moderasyon", DialogSeverity.Error);
        }
    }

    /// <summary>
    /// Right-click → "YouTube'da kullanıcıyı banla". Username for YouTube messages
    /// is the channel id (UCxxx...) — the field <c>liveChatBans.insert</c>
    /// needs as <c>bannedUserChannelId</c>. liveChatId is resolved on demand
    /// by the moderation service.
    /// </summary>
    [RelayCommand]
    private async Task BanYouTubeUser(ChatMessageViewModel? msg)
    {
        if (msg is null || _youTubeModeration is null) return;
        if (!string.Equals(msg.Platform, "youtube", StringComparison.OrdinalIgnoreCase)) return;

        var displayName = msg.Display;
        if (!_dialogs.Confirm(
            $"'{displayName}' kullanıcısı YouTube canlı yayında kalıcı olarak banlansın mı?",
            "YouTube ban")) return;

        try
        {
            await _youTubeModeration.BanUserAsync(msg.Username).ConfigureAwait(true);
            _dialogs.Show($"{displayName} banlandı.", "YouTube moderasyon");
        }
        catch (ModerationException ex)
        {
            _dialogs.Show(ex.Message, "YouTube moderasyon", DialogSeverity.Warning);
        }
        catch (Exception ex)
        {
            _dialogs.Show($"Beklenmeyen hata: {ex.Message}", "YouTube moderasyon", DialogSeverity.Error);
        }
    }

    /// <summary>
    /// Right-click → "YT: Banı kaldır". Lifts a ban placed earlier this
    /// session (liveChatBans.delete). Only works while the ban id is still
    /// cached; otherwise the service surfaces a friendly message.
    /// </summary>
    [RelayCommand]
    private async Task UnbanYouTubeUser(ChatMessageViewModel? msg)
    {
        if (msg is null || _youTubeModeration is null) return;
        if (!string.Equals(msg.Platform, "youtube", StringComparison.OrdinalIgnoreCase)) return;

        var displayName = msg.Display;
        if (!_dialogs.Confirm(
            $"'{displayName}' kullanıcısının YouTube banı kaldırılsın mı?",
            "YouTube ban kaldır")) return;

        try
        {
            await _youTubeModeration.UnbanUserAsync(msg.Username).ConfigureAwait(true);
            _dialogs.Show($"{displayName} kullanıcısının banı kaldırıldı.", "YouTube moderasyon");
        }
        catch (ModerationException ex)
        {
            _dialogs.Show(ex.Message, "YouTube moderasyon", DialogSeverity.Warning);
        }
        catch (Exception ex)
        {
            _dialogs.Show($"Beklenmeyen hata: {ex.Message}", "YouTube moderasyon", DialogSeverity.Error);
        }
    }

    /// <summary>
    /// Right-click → "FB'de yorumu sil". The Facebook ingestor stores the
    /// Graph comment id in <c>ChatMessage.ExternalId</c>, which is exactly what
    /// <c>DELETE /{comment-id}</c> expects, so it passes through unchanged.
    /// </summary>
    [RelayCommand]
    private async Task DeleteFacebookComment(ChatMessageViewModel? msg)
    {
        if (msg is null || _facebookModeration is null) return;
        if (!string.Equals(msg.Platform, "facebook", StringComparison.OrdinalIgnoreCase)) return;

        var commentId = msg.Message.ExternalId;
        if (string.IsNullOrEmpty(commentId))
        {
            _dialogs.Show(
                "Bu mesaj Facebook üzerinden gelmedi (orijinal yorum kimliği yok), silinemez.",
                "Facebook moderasyon");
            return;
        }

        if (!_dialogs.Confirm(
            $"'{msg.Display}' kullanıcısının yorumu Facebook'tan silinsin mi?",
            "Facebook moderasyon")) return;

        try
        {
            await _facebookModeration.DeleteCommentAsync(commentId).ConfigureAwait(true);
            _dialogs.Show("Yorum silindi.", "Facebook moderasyon");
        }
        catch (ModerationException ex)
        {
            _dialogs.Show(ex.Message, "Facebook moderasyon", DialogSeverity.Warning);
        }
        catch (Exception ex)
        {
            _dialogs.Show($"Beklenmeyen hata: {ex.Message}", "Facebook moderasyon", DialogSeverity.Error);
        }
    }

    /// <summary>
    /// Right-click → "FB'de kullanıcıyı banla". Username for Facebook messages
    /// is the page-scoped id from <c>from.id</c>, which
    /// <c>POST /{page-id}/blocked</c> takes as <c>psid</c>. Note the ban covers
    /// the whole Page, not just the current live — that's the only granularity
    /// Meta exposes, so the confirmation says so explicitly.
    /// </summary>
    [RelayCommand]
    private async Task BanFacebookUser(ChatMessageViewModel? msg)
    {
        if (msg is null || _facebookModeration is null) return;
        if (!string.Equals(msg.Platform, "facebook", StringComparison.OrdinalIgnoreCase)) return;

        if (string.IsNullOrEmpty(msg.Username))
        {
            _dialogs.Show(
                "Bu mesajda Facebook kullanıcı kimliği yok, banlanamaz.",
                "Facebook ban");
            return;
        }

        var displayName = msg.Display;
        if (!_dialogs.Confirm(
            $"'{displayName}' kullanıcısı Page'den kalıcı olarak banlansın mı? " +
            "Ban yalnızca bu yayını değil, Page'in tüm içeriğini kapsar.",
            "Facebook ban")) return;

        try
        {
            await _facebookModeration.BanUserAsync(msg.Username).ConfigureAwait(true);
            _dialogs.Show($"{displayName} banlandı.", "Facebook moderasyon");
        }
        catch (ModerationException ex)
        {
            _dialogs.Show(ex.Message, "Facebook moderasyon", DialogSeverity.Warning);
        }
        catch (Exception ex)
        {
            _dialogs.Show($"Beklenmeyen hata: {ex.Message}", "Facebook moderasyon", DialogSeverity.Error);
        }
    }

    /// <summary>
    /// Right-click → "FB'de banı kaldır". Recovery path for a mis-click on the
    /// ban command. Facebook needs only the PSID to lift a block, so — unlike
    /// the YouTube equivalent — this keeps working after a restart and can be
    /// invoked from any surviving message by that user.
    /// </summary>
    [RelayCommand]
    private async Task UnbanFacebookUser(ChatMessageViewModel? msg)
    {
        if (msg is null || _facebookModeration is null) return;
        if (!string.Equals(msg.Platform, "facebook", StringComparison.OrdinalIgnoreCase)) return;

        if (string.IsNullOrEmpty(msg.Username))
        {
            _dialogs.Show(
                "Bu mesajda Facebook kullanıcı kimliği yok, banlanamaz.",
                "Facebook ban kaldır");
            return;
        }

        var displayName = msg.Display;
        if (!_dialogs.Confirm(
            $"'{displayName}' kullanıcısının Page banı kaldırılsın mı?",
            "Facebook ban kaldır")) return;

        try
        {
            await _facebookModeration.UnbanUserAsync(msg.Username).ConfigureAwait(true);
            _dialogs.Show($"{displayName} kullanıcısının banı kaldırıldı.", "Facebook moderasyon");
        }
        catch (ModerationException ex)
        {
            _dialogs.Show(ex.Message, "Facebook moderasyon", DialogSeverity.Warning);
        }
        catch (Exception ex)
        {
            _dialogs.Show($"Beklenmeyen hata: {ex.Message}", "Facebook moderasyon", DialogSeverity.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanWrite))]
    private async Task AddChatSenderToBlacklistAsync(ChatMessageViewModel? msg)
    {
        if (msg is null) return;
        await BlacklistPrefilledAsync(msg.Platform, msg.Username, msg.Handle, msg.Message.DisplayName);
    }

    [RelayCommand(CanExecute = nameof(CanWrite))]
    private async Task AddQueueRowToBlacklistAsync(LabelViewModel? row)
    {
        if (row is null) return;
        await BlacklistPrefilledAsync(row.Label.Platform, row.Username, row.Handle, row.Label.DisplayName);
    }

    /// <summary>Kimliği hazır gelen (sohbet/kuyruk satırı) kara liste akışı:
    /// sebep çekmecede sorulur, onaylanırsa kayıt işaretlenir.</summary>
    /// <param name="shownName">Çekmecenin salt okunur kutusunda görünen tanıtıcı (satırın <c>Handle</c>'ı: öbür
    /// platformlarda eskisi gibi kullanıcı adı, kanal kimlikli YouTube satırında handle). Kimlik
    /// <paramref name="username"/>'dir ve kutudan okunmaz: YouTube'da kanal kimliği ekrana basılmaz.</param>
    /// <param name="displayName">Satırın HAM görünen adı (mesajın ya da etiketin). Kanal kimlikli YouTube müşterisi
    /// bu çağrıda açılıyorsa kaydına yazılır (adı olmadan açılan satır kara liste sayfasında okunamazdı); öbür
    /// platformlarda servis onu yok sayar, satır eskisi gibi açılır.</param>
    private async Task BlacklistPrefilledAsync(string platform, string username, string shownName, string? displayName)
    {
        if (_drawers is null) return;   // yalnız testte; bkz. alanın notu

        Views.Drawers.AddToBlacklistDrawer? view = null;
        var ok = await _drawers.ShowAsync("Kara Listeye Al",
            d => view = Views.Drawers.AddToBlacklistDrawer.Create(
                d, Views.Drawers.AddToBlacklistDrawer.DrawerMode.Prefilled,
                platform, username, shownName));
        if (!ok) return;

        _customers.EnsureBlacklistedManual(platform, username, view!.ReasonText, displayName);
        RefreshHighlights();
    }

    [RelayCommand]
    private async Task OpenCustomerDetailFromChatAsync(ChatMessageViewModel? msg)
    {
        if (msg is null) return;
        var customer = _customerRepo.FindByPlatformAndUsername(msg.Platform, msg.Username);
        if (customer is null)
        {
            _dialogs.Show("Bu kullanıcı henüz kayıtlı değil.", "Müşteri yok");
            return;
        }
        await ShowCustomerDetailAsync(customer.Id);
    }

    [RelayCommand]
    private async Task OpenCustomerDetailFromQueueAsync(LabelViewModel? row)
    {
        if (row is null) return;
        await ShowCustomerDetailAsync(row.CustomerId);
    }

    [RelayCommand]
    private async Task OpenCustomerSearchAsync()
    {
        if (_drawers is null) return;   // yalnız testte; bkz. alanın notu

        var vm = App.Host.Services.GetRequiredService<CustomerSearchViewModel>();
        vm.RefreshSearch();
        await _drawers.ShowAsync("Müşteriler",
            _ => Views.Drawers.CustomerSearchDrawer.Create(vm));
    }

    /// <summary>Delete kısayolu yalnız Kuyruk sekmesinde: "Basılanlar" açıkken kuyruğun görünmeyen
    /// seçimini iptal etmek operatörün kastı olamaz.</summary>
    [RelayCommand(CanExecute = nameof(CanWrite))]
    private async Task DeleteSelectedFromQueueViaShortcut()
    {
        if (IsPrintedTabActive) return;
        await RemoveSelectedFromQueue();
    }

    [RelayCommand]
    private async Task OpenShortcutHelpAsync()
    {
        if (_pages is null) return;   // yalnız testte
        var registry = App.Host.Services.GetRequiredService<OrderDeck.Core.Shortcuts.ShortcutRegistry>();
        await _pages.ShowAsync("shortcuts", "Kısayollar",
            _ => Views.Pages.ShortcutHelpPage.Create(registry));
    }

    /// <summary>Müşteri detay çekmecesini açar — sohbetten, kuyruktan ya da "Basılanlar"dan. Kapanınca
    /// "Basılanlar" (liste, rozetler, sekme sayısı) HER yoldan tazelenir: detayda iptal/geri alma, dekont,
    /// kargoya verme yapılmış olabilir; yalnız Basılanlar'dan açılan yolda tazelenirken öbür yollarda
    /// liste bayat kalıyor, iptal edilmiş satır yeniden basılmak üzere seçilebiliyordu.</summary>
    private async Task ShowCustomerDetailAsync(string customerId, Func<bool>? isBankScopeCurrent = null,
        Func<DbWrite, bool>? isBankScopeCurrentOnWrite = null)
    {
        if (_drawers is null) return;   // yalnız testte; bkz. alanın notu
        try
        {
            if (CustomerDetailSeam is not null) await CustomerDetailSeam(customerId);
            else await OpenCustomerDetailDrawerAsync(customerId, isBankScopeCurrent, isBankScopeCurrentOnWrite);
        }
        finally
        {
            RefreshPrintedLabels();
            AfterLabelsCancelled();
            // W04/W06: kartın yayın dışı satışı ve iptali komut yanıtıyla yerele yazılır; akış turu onları değişmemiş
            // bulur, SalesChanged yükselmez. "Yayın dışı (N)" her yazımda CommandLabelsWritten ile (kart hangi yoldan
            // açılmış olursa olsun), kart kapanınca burada bir kez daha tazelenir.
            RefreshOffBroadcastLabels();
        }
    }

    /// <summary>Müşteri detayının açılışı (test dikişi): testte App.Host yok; verilirse DI'daki görünüm
    /// modeli yerine bu koşar.</summary>
    internal Func<string, Task>? CustomerDetailSeam { get; set; }

    /// <summary>Yükleme BURADA, view'da değil (Faz 3 kuralı); müşteri bulunamazsa çekmece hiç açılmıyor.</summary>
    private async Task OpenCustomerDetailDrawerAsync(string customerId, Func<bool>? isBankScopeCurrent,
        Func<DbWrite, bool>? isBankScopeCurrentOnWrite)
    {
        var vm = App.Host.Services.GetRequiredService<CustomerDetailViewModel>();
        var loaded = vm.Load(customerId, isBankScopeCurrent, isBankScopeCurrentOnWrite);
        if (!vm.CheckBankScope()) return;
        if (!loaded && isBankScopeCurrent is not null)
        {
            await ShowMissingBankCustomerAsync();
            return;
        }
        if (!loaded)
        {
            _dialogs.Show("Müşteri kaydı bulunamadı.", "Müşteri Detayı");
            return;
        }
        // Detaydaki yedek çekmecesinde onaylanan yedek kuyruktaysa ekrandaki kopyası HEMEN güncellenir.
        vm.BackupConfirmed = OnBackupConfirmed;
        Services.Drawers.Drawer? openedDrawer = null;
        var completion = _drawers!.ShowAsync("Müşteri Detayı", drawer =>
        {
            openedDrawer = drawer;
            var view = Views.Drawers.CustomerDetailDrawer.Create(vm);
            if (isBankScopeCurrent is not null)
            {
                RegisterBankCustomerDrawer(drawer);
                vm.BankDrawers = (drawer, RegisterBankCustomerDrawer);
            }
            return view;
        });
        if (isBankScopeCurrent is not null && !completion.IsCompleted)
        {
            _ = vm.ReloadBalanceAsync();
            if (!vm.CheckBankScope()) openedDrawer?.Finish(false);
        }
        await completion;
    }

    private void RefreshHighlights()
    {
        RefreshChatSenderMarks();
        foreach (var vm in PrintQueue)
        {
            var c = _customerRepo.GetById(vm.CustomerId);
            vm.IsCustomerBlacklisted = c?.IsBlacklisted ?? false;
        }
    }

    /// <summary>
    /// Ekrandaki sohbet satırlarının iki işaretini (kara liste vurgusu, "Kayıtlı" rozeti) depodan yeniden okur.
    /// Gönderen başına TEK depo çağrısı (birkaç dizin araması), satır başına değil: listede 500 satıra kadar
    /// mesaj durur ama gönderen sayısı çok daha azdır ve bu yol yayın sırasında, her yeni form kaydında arayüz
    /// iş parçacığında koşar.
    /// </summary>
    private void RefreshChatSenderMarks()
    {
        foreach (var sender in ChatMessages.GroupBy(m => (m.Platform, m.Username)))
        {
            var marks = _customerRepo.GetChatSenderMarks(sender.Key.Platform, sender.Key.Username);
            foreach (var row in sender)
            {
                row.IsSenderBlacklisted = marks.IsBlacklisted;
                row.IsSenderRegistered = marks.IsRegistered;
            }
        }
    }

    private void OnBannerAutoDrawRequested() => DrawGiveawayNowCommand.Execute(null);

    private bool _disposed;

    /// <summary>
    /// Ctor'da başlatılan HER timer'ı durdurur ve ctor'da bağlanan HER olayı
    /// çözer. İkisi de tek tek sayılmak zorunda: çalışan bir DispatcherTimer
    /// <c>Dispatcher._timers</c> içinde GÜÇLÜ referansla durur, yani Tick
    /// handler'ı üzerinden bu VM'in tüm nesne grafiğini (SQLite bağlantısı,
    /// lisans servisi, chat bus) sonsuza dek kökler. Uygulamada shell tek
    /// örnek olduğu için görünmezdi; testte harness başına bir VM üretiliyor
    /// ve xunit iş parçacığını yeniden kullandığı için sızıntı koşu boyunca
    /// birikiyordu (harness başına 3 timer). <c>_chatHealthTimer</c> burada
    /// EKSİKTİ — eksik bir Dispose, hiç olmayanla aynı sonucu veriyordu.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_bankStateSource is not null) _bankStateSource.BankStateChanged -= OnBankStateChanged;
        if (_catalogSync is not null) _catalogSync.CatalogReplaced -= OnCatalogReplaced;
        EndGelenOdemeler();

        _chatFlushTimer?.Stop();
        _chatFlushTimer = null;
        _chatHealthTimer?.Stop();
        _chatHealthTimer = null;
        _heroTimer?.Stop();
        _heroTimer = null;
        StopChatRefreshTimer();

        _giveaways.WinnersDrawn -= OnGiveawayWinnersDrawn;
        _intakeSync.SubmissionsSynced -= OnIntakeSubmissionsSynced;
        _licenseService.StatusChanged -= OnLicenseStatusChanged;
        _licenseService.HeartbeatStateChanged -= OnHeartbeatStateChanged;
        Banner.AutoDrawRequested -= OnBannerAutoDrawRequested;
        if (_printedNavigator is not null) _printedNavigator.Requested -= OnPrintedLabelsRequested;
        if (_orderSync is not null) _orderSync.PushOutcome -= OnSalesPushOutcome;
        if (_salesPull is not null)
        {
            _salesPull.SalesChanged -= OnSalesChanged;
            _salesPull.PendingCommandsSettled -= OnPendingCommandsSettled;
            _salesPull.TourCompleted -= OnSalesTourCompleted;
            _salesPull.FirstCatchUpCompleted -= OnFirstCatchUpCompleted;
            _salesPull.ModeOffStarted -= OnSalesModeOffStarted;
            _salesPull.ModeOffFinished -= OnSalesModeOffFinished;
        }
        _editor.DeferredPrintSettled -= OnPendingCommandsSettled;
        _editor.CommandLabelsWritten -= OnCommandLabelsWritten;

        Banner.Dispose();
        _busSubscription.Dispose();
    }
}
