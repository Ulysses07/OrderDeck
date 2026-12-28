using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OrderDeck.App.Formatting;
using OrderDeck.App.Services.Drawers;
using OrderDeck.App.Services.Sales;
using OrderDeck.App.Services.Sync;
using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Sessions;
using OrderDeck.Core.Storage;
using OrderDeck.Core.Storage.Repositories;
using OrderDeck.Licensing.Api;

namespace OrderDeck.App.ViewModels;

public sealed partial class CustomerDetailViewModel : ViewModelBase
{
    private const string BankScopeChangedMessage = "Banka kapsamı değişti. Müşteri kartını yeniden açın.";
    private const string RecipientPaysChangedMessage =
        "Bağlı hesaplar veya alıcı ödemeli işareti değişti. İşaret görünüyorsa işlemi yeniden onaylayın.";
    private const string InvoiceChangedMessage =
        "Bağlı hesaplar veya fatura bilgisi değişti. Bilgi görünüyorsa işlemi yeniden onaylayın.";

    private readonly CustomerRepository _customers;
    private readonly LabelRepository _labels;
    private readonly LabelService _labelService;
    private readonly GiveawayRepository _giveaways;
    private readonly StreamSessionService _sessions;
    private readonly LicenseApiClient _api;
    private readonly ILogger<CustomerDetailViewModel>? _log;

    /// <summary>Çekmece açmanın tek yolu (spec §6). Çekmece gerektirmeyen testlerde null kalabilir.</summary>
    private readonly IDrawerService? _drawers;

    // Yalnız havaleden açılan kart ve onun işlem çekmeceleri aynı karara bağlıdır.
    internal (Drawer Card, Action<Drawer> Register)? BankDrawers { get; set; }

    private Task<bool> ShowDrawerAsync(string title, Func<Drawer, object> buildContent)
    {
        if (BankDrawers is not { } bank) return _drawers!.ShowAsync(title, buildContent);
        // Örneğin etiket iptali tamamlandığında kart kapanmış veya örtülmüş olabilir.
        if (!bank.Card.IsTop || bank.Card.Completion.IsCompleted) return Task.FromResult(false);
        return _drawers!.ShowAsync(title, drawer =>
        {
            var content = buildContent(drawer);
            bank.Register(drawer);
            return content;
        });
    }

    /// <summary>Açık kargo dosyası sayımı (iki açık kargo uyarısı). DI kayıtlı tekil örneği verir;
    /// testlerin çoğu vermez — uyarı o zaman hiç gösterilmez.</summary>
    private readonly ShipmentRepository? _shipments;

    /// <summary>Açık kargo uyarısının hesap dökümü (<see cref="ShipmentService.PoolAccounts"/>, spec 2026-12-21 §6). DI
    /// verir; verilmezse uyarı dökümsüz yazılır.</summary>
    private readonly ShipmentService? _shipmentService;

    /// <summary>Son açılışın üye satırları (<see cref="CustomerRepository.GetPaymentPersonForCard"/>): öbür üyelerin
    /// bakiye satırının hesap metni bunlardan kurulur.</summary>
    private IReadOnlyList<Customer> _cardMembers = [];

    /// <summary>İptal, iptali geri alma ve yedek onayının tek karar noktası (spec 2026-10-13 §5.3 "Müşteri kartı"):
    /// mod Off'ta bugünkü <see cref="LabelService"/> çağrısı, mod On'da devredilmiş yayının etiketi komutla. DI
    /// yönlendiriciyi verir; verilmezse (testlerin çoğu) yalnız yerel düzenleyici.</summary>
    private readonly ILabelEditor _editor;

    /// <summary>"Ürün ekle"nin yerel katalog kopyası (plan 2026-12-18 W06). DI verir; verilmezse düğme görünmez.</summary>
    private readonly CatalogReplicaRepository? _catalog;

    /// <summary>Yedek çekmecesinde bir yedek onaylandı (Id) — kabuk, yedek kuyruktaysa ekrandaki kopyasını
    /// HEMEN günceller (çekmece açıkken de kuyruk görünüyor; kâğıt ise baskıdan hemen önce veritabanından
    /// okunur, §5.6). Null = bildirilmez.</summary>
    public Action<string>? BackupConfirmed { get; set; }

    private string? _customerId;
    private PaymentPerson? _paymentPerson;
    private Func<bool>? _isBankScopeCurrent;
    private Func<DbWrite, bool>? _isBankScopeCurrentOnWrite;
    private bool _bankScopeChanged;

    [ObservableProperty][NotifyPropertyChangedFor(nameof(Display))][NotifyPropertyChangedFor(nameof(HeaderName))] private string _username = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Display))][NotifyPropertyChangedFor(nameof(HeaderName))] private string _platform = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Display))][NotifyPropertyChangedFor(nameof(HeaderName))] private string? _displayName;

    /// <summary>Gösterilecek ad: DisplayName varsa o, yoksa tanıtıcıya düşer
    /// (<see cref="CustomerIdentity.NameOf"/>). YouTube'da Username = channelId (kalıcı
    /// kimlik) ama operatöre okunabilir ad (DisplayName, ör. @handle) gösterilir; o da
    /// boşsa Ad Soyad ya da yer tutucu — kanal kimliğinin kendisi hiçbir zaman. Bekleyen yönlendirmeli
    /// kopyanın emekli yerel adı (göç 055) özgün adıyla basılır (<see cref="CustomerIdentity.UnretiredUsernameOf"/>).</summary>
    public string Display => CustomerIdentity.NameOf(Platform, CustomerIdentity.UnretiredUsernameOf(Username, _customerId),
        DisplayName, FullName);

    /// <summary>Başlıkta gösterilecek ad: kayıt formundaki gerçek Ad Soyad varsa o,
    /// yoksa platform takma adına (Display) düşer.</summary>
    public string HeaderName => string.IsNullOrWhiteSpace(FullName) ? Display : FullName!;

    /// <summary>Kişinin bağlı tüm platform kimlikleri ("Instagram: nick",
    /// "YouTube: @handle"). Birleşik müşteride birden çok satır olur.</summary>
    public ObservableCollection<string> Identities { get; } = new();
    [ObservableProperty] private string _firstSeenLabel = "";
    [ObservableProperty] private string _lastSeenLabel  = "";
    [ObservableProperty] private int    _totalLabelsPrinted;
    [ObservableProperty] private decimal _totalAmount;
    [ObservableProperty] private bool   _isBlacklisted;
    [ObservableProperty] private string? _blacklistReason;
    [ObservableProperty] private string _blacklistedAtLabel = "";
    [ObservableProperty] private string _notesEdit = "";

    /// <summary>Kişinin birden fazla açık kargo dosyası varsa uyarı metni, yoksa null.</summary>
    [ObservableProperty] private string? _openShipmentWarning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearRecipientPaysCommand))]
    private bool _recipientPaysActive;

    [ObservableProperty] private string? _recipientPaysMessage;

    /// <summary>Son iptal/geri alma işleminin satır içi sonucu (uygulanamayan etiketler ve sebebi; §5.3, §5.7);
    /// sorun yoksa null. Pop-up yok. Seçim değişince kalkar.</summary>
    [ObservableProperty] private string? _labelsMessage;

    /// <summary>"Seçilenleri İptal Et" pasifse sebebi (araç ipucu, §5.7): iptal edilecek etiketlerin hepsi sunucu
    /// istiyor ve sunucu kullanılamıyor. Karışık seçim etkin kalır.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelSelectedCommand))]
    private string? _cancelBlockedReason;

    /// <summary>"İptali Geri Al" pasifse sebebi (araç ipucu, §5.7).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UncancelSelectedCommand))]
    private string? _uncancelBlockedReason;

    // Kayıt formu / iletişim bilgileri (form doldurulduysa dolu; chat-only müşteride boş).
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasContactInfo))][NotifyPropertyChangedFor(nameof(HeaderName))][NotifyPropertyChangedFor(nameof(Display))] private string? _fullName;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasContactInfo))][NotifyPropertyChangedFor(nameof(IsSmsRevocationAvailable))]
    [NotifyPropertyChangedFor(nameof(IsSmsRevokeActionVisible))][NotifyCanExecuteChangedFor(nameof(RevokeSmsCommand))]
    private string? _phone;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasContactInfo))] private string? _email;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasContactInfo))] private string? _address;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasContactInfo))] private string? _tckn;

    /// <summary>Şirket adına fatura satırı (<see cref="InvoiceText.CardLine"/>; spec 2026-12-23 §8): kişinin silinmemiş
    /// üyelerinden <see cref="InvoiceBlockRule.PickForPerson"/>, kart ve Dönem Raporu'nun tek kuralı. Silinmiş üye aday
    /// değildir: boşaltılmış satırın kalan damgası kaldırma okunur, canlı satırlardaki bloğu gizlerdi. Blok yoksa ya da
    /// kaldırılmışsa null, satır hiç yok ("Bireysel" yazılmaz). Salt okunur; masaüstünde tek düzenleme kaldırmadır
    /// (<see cref="RemoveInvoiceCommand"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasContactInfo))]
    [NotifyCanExecuteChangedFor(nameof(RemoveInvoiceCommand))]
    private string? _invoiceLine;

    /// <summary>"Şirket faturasını kaldır"ın satır içi sonucu; sorun yoksa null.</summary>
    [ObservableProperty] private string? _invoiceMessage;

    /// <summary>Gösterilen satırın dayanağı: kişinin canlı üyelerinin (Id, blok damgası) kümesi. Kaldırma bu kümeyle
    /// onaylanır (<see cref="CustomerRepository.TryClearInvoiceForPerson"/>).</summary>
    private IReadOnlyList<(string Id, long? InvoiceChangedAt)> _invoiceMembers = [];

    // Alan kaynağı (spec 2026-12-21 §6): değer açılan satırda boş olup kişinin başka (canlı) hesabından geldiyse
    // "(@hesap kaydından)", açılan satırdansa null. TCKN'nin kaynağı yok: başka hesaptan hiç gösterilmez (KVKK).
    [ObservableProperty] private string? _fullNameSource;
    [ObservableProperty] private string? _phoneSource;
    [ObservableProperty] private string? _emailSource;
    [ObservableProperty] private string? _addressSource;

    /// <summary>Kişinin birden çok hesabı var: etiket satırında hesap metni görünür (spec 2026-12-21 §6).</summary>
    [ObservableProperty] private bool _showLabelAccounts;

    /// <summary>Satır kipinde bakiyesi gösterilen satır (temsil satırı) dışındaki üyelerin sıfır olmayan bakiyeleri:
    /// "Diğer hesaplardaki bakiye: Instagram @b 50,00 TL" (spec 2026-12-21 §6). Havuz kipinde ve yokken null.</summary>
    [ObservableProperty] private string? _otherMemberBalances;

    /// <summary>Form üzerinden en az bir iletişim alanı toplandıysa true —
    /// detay dialog'unda "İletişim" bölümünü göstermek için. Fatura satırı da sayılır.</summary>
    public bool HasContactInfo =>
        !string.IsNullOrWhiteSpace(Phone) || !string.IsNullOrWhiteSpace(Email) ||
        !string.IsNullOrWhiteSpace(Address) || !string.IsNullOrWhiteSpace(FullName) ||
        !string.IsNullOrWhiteSpace(Tckn) || !string.IsNullOrWhiteSpace(InvoiceLine);

    /// <summary>Header for the labels section. Reflects whether we're scoped to
    /// the active stream session (most common path) or the full lifetime
    /// history (when no stream is running).</summary>
    [ObservableProperty] private string _labelsSectionTitle = "Etiketler";

    /// <summary>Bound to the DataGrid SelectionChanged in the dialog code-behind
    /// so the cancel/uncancel buttons can flip CanExecute based on whether the
    /// current selection contains active or already-cancelled rows.</summary>
    public ObservableCollection<CustomerLabelRow> SelectedLabels { get; } = new();

    public ObservableCollection<CustomerLabelRow>    Labels    { get; } = new();
    public ObservableCollection<CustomerGiveawayRow> Giveaways { get; } = new();

    /// <summary>Müşteri bakiye satırları (server-side ledger).</summary>
    public ObservableCollection<BalanceTransactionRow> BalanceTransactions { get; } = new();

    [ObservableProperty] private decimal _balanceAmount;
    [ObservableProperty] private string _balanceLabel = "0,00 TL";
    [ObservableProperty] private bool _balanceLoaded;
    [ObservableProperty] private string? _balanceError;

    // ─── SMS reddi (müşteri yayıncıya "SMS istemiyorum" dedi) ─────────────────
    // Kart yalnız geri çekme yönünde çalışır: izni açan eylem yok ve olmayacak — onay yalnız kişinin kendi
    // eylemiyle (kayıt formu, uygulamaya kayıt) verilir (spec §5.2b). Ret kuyruğa yazılır, hemen gönderilir;
    // durum sunucudan okunur (başka bilgisayarın ya da uygulamanın yazdığı ret de görünsün).

    private const string SmsRevocationConfirmText =
        "Müşteri SMS almak istemediğini sana bildirdiyse onayla.\n\n"
        + "Ret, markanın İYS kaydına yazılır ve numara toplu SMS listesinden hemen çıkar. "
        + "Bu ekrandan geri alınamaz: müşteri yeniden SMS isterse kayıt formunu kendisi doldurmalı.";

    /// <summary>DI verir; verilmezse (testlerin çoğu) SMS satırı görünmez.</summary>
    private readonly Services.Sms.SmsRevocationService? _smsRevocations;

    /// <summary>Durum okuması sürümü: kart başka müşteriye geçtiyse ya da eylem sürerken gelen eski cevap yeni
    /// durumu ezmesin.</summary>
    private int _smsRevocationVersion;

    /// <summary>SMS reddi satırının durumu; okunana kadar null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SmsRevocationText))]
    [NotifyPropertyChangedFor(nameof(IsSmsRevokeActionVisible))]
    [NotifyCanExecuteChangedFor(nameof(RevokeSmsCommand))]
    private Services.Sms.SmsRevocationCardState? _smsRevocation;

    /// <summary>Kartta SMS satırı gösterilir mi: telefon var ve servis kurulu.</summary>
    public bool IsSmsRevocationAvailable => _smsRevocations is not null && !string.IsNullOrWhiteSpace(Phone);

    /// <summary>"SMS istemiyor" düğmesi görünür mü: durum okundu, ne ret var ne bekleyen ret (sunucuya
    /// ulaşılamıyorsa da görünür — kuyruk bekletir). Ret kayıtlıyken ya da numara cep değilken gizli;
    /// açıklama satırı nedenini söyler.</summary>
    public bool IsSmsRevokeActionVisible => IsSmsRevocationAvailable
        && SmsRevocation?.Status is Services.Sms.SmsRevocationCardStatus.NotRevoked
            or Services.Sms.SmsRevocationCardStatus.Unknown;

    /// <summary>SMS satırının açıklaması (durum yokken boş).</summary>
    public string? SmsRevocationText => SmsRevocation switch
    {
        { Status: Services.Sms.SmsRevocationCardStatus.Revoked, At: { } at } =>
            $"SMS reddi kayıtlı ({TrFormats.DateTime(at.ToUnixTimeSeconds())}). Toplu SMS listesine alınmaz.",
        { Status: Services.Sms.SmsRevocationCardStatus.Revoked } => "SMS reddi kayıtlı. Toplu SMS listesine alınmaz.",
        { Status: Services.Sms.SmsRevocationCardStatus.Pending } =>
            "Ret kaydedildi; bağlantı gelince İYS'ye bildirilecek. Toplu SMS listesine alınmaz.",
        { Status: Services.Sms.SmsRevocationCardStatus.InvalidPhone } =>
            "Numara cep telefonu değil; İYS'ye ret yazılamaz.",
        { Status: Services.Sms.SmsRevocationCardStatus.Unknown } =>
            "Ret durumu alınamadı (sunucuya ulaşılamıyor). Ret yine girilebilir; bağlantı gelince gönderilir.",
        _ => null,
    };

    /// <summary>Durumu (yeniden) okur. Load ateşle-unut çağırır; hata Task'ta yutulmasın diye içeride yakalanır.</summary>
    public async Task ReloadSmsRevocationAsync()
    {
        var version = Interlocked.Increment(ref _smsRevocationVersion);
        var phone = Phone;
        if (_smsRevocations is null || string.IsNullOrWhiteSpace(phone))
        {
            SmsRevocation = null;
            return;
        }

        Services.Sms.SmsRevocationCardState state;
        try { state = await _smsRevocations.GetStateAsync(phone, CancellationToken.None); }
        catch (Exception ex)
        {
            _log?.LogWarning("SMS reddi durumu okunamadı ({ErrorType})", ex.GetType().Name);
            state = new Services.Sms.SmsRevocationCardState(Services.Sms.SmsRevocationCardStatus.Unknown);
        }
        if (version == Volatile.Read(ref _smsRevocationVersion) && phone == Phone) SmsRevocation = state;
    }

    /// <summary>Ret girilebilir mi: düğme görünüyor ve onay sorulabiliyor (çekmece yoksa — yalnız testte —
    /// onaysız ret yazılmaz).</summary>
    private bool CanRevokeSms() => IsSmsRevokeActionVisible && _drawers is not null;

    [RelayCommand(CanExecute = nameof(CanRevokeSms))]
    private async Task RevokeSmsAsync()
    {
        var phone = Phone;
        if (_smsRevocations is null || _drawers is null || string.IsNullOrWhiteSpace(phone)) return;

        var confirmed = await ShowDrawerAsync("SMS reddi",
            drawer => Views.Drawers.MessageDrawer.ForConfirm(drawer, SmsRevocationConfirmText, "Ret bildir"));
        if (!confirmed || phone != Phone) return;

        // Ret geri alınamaz, kart ise açıkken telefonu yeniden hesaplamaz (2 sn'lik yenileme yalnız hesapları okur).
        // Numarayı veren hesap kişiden ayrıldıysa (başka bilgisayardaki Ayır, KVKK silmesi) o numaraya ret yazılmaz.
        if (!IsSmsPhoneStillOnCard(phone)) return;

        // Sürüm, kuyruğa yazımdan ÖNCE ilerler: araya düşen eski bir okuma "ret yok" diye eylemi yeniden açmasın.
        Interlocked.Increment(ref _smsRevocationVersion);
        var item = _smsRevocations.Enqueue(phone);
        if (item is null)
        {
            // Numara cep değil ya da seçili lisans yok (retin sahibi marka bilinmez): kart nedeni uydurmaz, gerçek
            // durumu yeniden okur.
            await ReloadSmsRevocationAsync();
            return;
        }
        SmsRevocation = new Services.Sms.SmsRevocationCardState(
            Services.Sms.SmsRevocationCardStatus.Pending, DateTimeOffset.FromUnixTimeSeconds(item.RecordedAt));

        try { await _smsRevocations.PushDueAsync(CancellationToken.None); }
        catch (Exception ex)
        {
            // Ret kuyrukta: arka plan servisi yeniden dener.
            _log?.LogWarning("SMS reddi hemen gönderilemedi ({ErrorType}); kuyrukta bekliyor", ex.GetType().Name);
        }
        await ReloadSmsRevocationAsync();
    }

    /// <summary>SMS reddinden hemen önce kişiyi yeniden okur, telefonu Load'un kuralıyla (<see cref="ContactField"/>)
    /// yeniden hesaplar: numara aynıysa true. Numara değiştiyse, açılan hesap kartta yoksa ya da okuma düşerse false
    /// (ret yazılmaz); okunan kart Load'daki gibi gösterilir, SMS satırı yeniden okunur. Günlüğe numara yazılmaz.</summary>
    private bool IsSmsPhoneStillOnCard(string phone)
    {
        if (_customerId is not { } customerId) return false;

        (PaymentPerson Person, IReadOnlyList<Customer> Members)? card = null;
        try { card = _customers.GetPaymentPersonForCard(customerId); }
        catch (Exception ex)
        {
            _log?.LogWarning("SMS reddi yazılmadı: kişi yeniden okunamadı ({ErrorType})", ex.GetType().Name);
        }

        if (card is { } read)
        {
            var opened = read.Members.FirstOrDefault(member => member.Id == read.Person.LeasedId);
            if (opened is not null
                && string.Equals(ContactField(read, m => m.Phone).Value, phone, StringComparison.Ordinal))
                return true;

            _log?.LogWarning("SMS reddi yazılmadı: {Reason}; kart yenilendi",
                opened is null ? "açılan hesap artık kartta yok" : "kartın numarası kişide değişti");
            ShowContactFields(read, opened);
        }

        // Load'daki gibi: SMS satırı kartın güncel numarasının durumunu yeniden okur, hesaplar yenilenir.
        SmsRevocation = null;
        if (IsSmsRevocationAvailable) _ = ReloadSmsRevocationAsync();
        if (card is { } shown) ShowPerson(shown);
        return false;
    }

    public CustomerDetailViewModel(
        CustomerRepository customers,
        LabelRepository labels,
        LabelService labelService,
        GiveawayRepository giveaways,
        StreamSessionService sessions,
        LicenseApiClient api,
        IDrawerService? drawers = null,
        ShipmentRepository? shipments = null,
        ILabelEditor? editor = null,
        ILogger<CustomerDetailViewModel>? log = null,
        CatalogReplicaRepository? catalog = null,
        SalesChangesPullService? salesPull = null,
        ShipmentService? shipmentService = null,
        Services.Sms.SmsRevocationService? smsRevocations = null)
    {
        _smsRevocations = smsRevocations;
        _salesPull = salesPull;
        _customers = customers;
        _labels = labels;
        _labelService = labelService;
        _giveaways = giveaways;
        _sessions = sessions;
        _api = api;
        _drawers = drawers;
        _shipments = shipments;
        _shipmentService = shipmentService;
        _editor = editor ?? new LocalLabelEditor(labelService);
        _log = log;
        _catalog = catalog;

        SelectedLabels.CollectionChanged += (_, _) =>
        {
            LabelsMessage = null;
            RefreshEditAvailability();
            CancelSelectedCommand.NotifyCanExecuteChanged();
            UncancelSelectedCommand.NotifyCanExecuteChanged();
        };
    }

    /// <summary>Seçime göre düğmelerin pasiflik sebebi (§5.7). Mod Off'ta yönlendirici yalnız kipi okur.</summary>
    private void RefreshEditAvailability()
    {
        var toCancel = SelectedLabels.Where(l => !l.IsCancelled).Select(l => l.Id).ToList();
        var toUncancel = SelectedLabels.Where(l => l.IsCancelled).Select(l => l.Id).ToList();
        CancelBlockedReason = toCancel.Count == 0 ? null : _editor.EditBlockedReason(toCancel);
        UncancelBlockedReason = toUncancel.Count == 0 ? null : _editor.EditBlockedReason(toUncancel);
    }

    /// <summary>Müşteri ve geçmişi yükler. Müşteri bulunamazsa veya banka kapsamı geçersizse false döner.</summary>
    public bool Load(string customerId, Func<bool>? isBankScopeCurrent = null,
        Func<DbWrite, bool>? isBankScopeCurrentOnWrite = null)
    {
        _isBankScopeCurrent = isBankScopeCurrent;
        _isBankScopeCurrentOnWrite = isBankScopeCurrentOnWrite;
        _bankScopeChanged = false;
        if (!CheckBankScope()) return false;

        var card = _customers.GetPaymentPersonForCard(customerId);
        var c = card.Members.FirstOrDefault(member => member.Id == card.Person.LeasedId);
        if (!CheckBankScope() || c is null) return false;

        // U12: Kart okuması taşınmış Id'yi asıl kayda çözer. Pencere GÜNCEL Id'yi saklar; metodun
        // geri kalanı (etiket, çekiliş, grup, bakiye okumaları) da onu kullanır. Kayıt yolları
        // (not, telefon) ayrıca kendileri çözer — pencere açıkken taşınma da olabilir.
        customerId = c.Id;
        _customerId = customerId;
        Username = c.Username;
        Platform = c.Platform;
        DisplayName = c.DisplayName;
        FirstSeenLabel = TrFormats.DateTime(c.FirstSeenAt);
        LastSeenLabel  = TrFormats.DateTime(c.LastSeenAt);
        // Başlık toplamları kişinin (spec 2026-12-21 §6): arama kartıyla aynı (Members.Sum).
        TotalLabelsPrinted = card.Members.Sum(m => m.TotalLabelsPrinted);
        TotalAmount = card.Members.Sum(m => m.TotalAmount);
        IsBlacklisted = c.IsBlacklisted;
        BlacklistReason = c.BlacklistReason;
        BlacklistedAtLabel = c.BlacklistedAt is long t ? TrFormats.DateTime(t) : "";
        NotesEdit = c.Notes ?? "";

        // Form / iletişim alanları kişi kapsamında (spec 2026-12-21 §6, PersonFieldRule): açılan satırda boşsa kişinin
        // canlı bir hesabından gelir, kaynağı yazılır; silinmiş üyeden hiçbir alan alınmaz. FullName = kayıt formundaki
        // gerçek Ad Soyad (ayrı kolon); kişide hiç yoksa açılan satırın platform takma adına (DisplayName) düşer.
        ShowContactFields(card, c);
        Tckn = c.Tckn;   // KVKK hassas alan: başka hesaptan taşınmaz

        // SMS reddi satırı: önceki kartın durumu görünmesin; yeni durum arka planda okunur.
        SmsRevocation = null;
        if (IsSmsRevocationAvailable) _ = ReloadSmsRevocationAsync();

        RecipientPaysMessage = null;
        ShowPerson(card);
        InvoiceMessage = null;
        ShowInvoice(card);
        RefreshOffBroadcastSaleAvailability();

        if (!CheckBankScope()) return false;
        ReloadLabels();
        if (!CheckBankScope()) return false;

        Giveaways.Clear();
        foreach (var g in _giveaways.GetParticipationsByPerson(card.Person)) Giveaways.Add(g);

        // Kişinin birden çok açık kargo dosyası olabilir (her hesap kendi dosyasında, yerel taşıma da iki dosya
        // bırakabilir). Eşik ve kargo kararı hepsini tek havuz sayar (ShipmentService) — operatörün yapacağı bir şey
        // yok, yalnız bilgilendirilir. Etiketi 0 olan dosya sayılmaz (spec 2026-12-21 §7.1).
        OpenShipmentWarning = OpenShipmentWarningOf(card.Person);

        if (!CheckBankScope()) return false;

        // Bankadan açılan kartın bakiye isteğini, çekmece açılışı yeniden doğrulandıktan sonra kabuk başlatır.
        if (isBankScopeCurrent is null) _ = ReloadBalanceAsync();

        return true;
    }

    private void ShowPerson((PaymentPerson Person, IReadOnlyList<Customer> Members) card)
    {
        _paymentPerson = card.Person;
        RecipientPaysActive = card.Person.RecipientPaysActive;

        var identities = card.Members.Select(member =>
            $"{CustomerIdentityText.PlatformLabel(member.Platform)}: {CustomerIdentityText.Handle(member)}").ToList();
        if (Identities.SequenceEqual(identities)) return;

        Identities.Clear();
        foreach (var identity in identities) Identities.Add(identity);
    }

    /// <summary>Fatura satırı kişi düzeyinde (<see cref="InvoiceLine"/>): adaylar kişinin silinmemiş üyeleri
    /// (<c>card.Person.Members[].Purged</c>). Gösterilen kümeyi de tutar (kaldırma onayı bununla doğrulanır).</summary>
    private void ShowInvoice((PaymentPerson Person, IReadOnlyList<Customer> Members) card)
    {
        var purged = card.Person.Members.Where(m => m.Purged).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var live = card.Members.Where(m => !purged.Contains(m.Id)).ToList();
        _invoiceMembers = live.Select(m => (m.Id, m.InvoiceChangedAt)).ToList();
        var block = InvoiceBlockRule.PickForPerson(
            live.Select(m => new InvoiceBlockCandidate(m.Id, m.GroupId, m.Invoice, m.InvoiceChangedAt)));
        InvoiceLine = block is null ? null : InvoiceText.CardLine(block);
    }

    /// <summary>Kişi kapsamındaki iletişim alanları ve kaynakları (TCKN hariç). Load ve SMS reddinden önceki doğrulama
    /// kartı bununla doldurur: kural tek yerde kalır. <paramref name="opened"/> açılan satır (Ad Soyad yedeği).</summary>
    private void ShowContactFields((PaymentPerson Person, IReadOnlyList<Customer> Members) card, Customer? opened)
    {
        _cardMembers = card.Members;
        (FullName, FullNameSource) = ContactField(card, m => m.FullName);
        if (FullName is null) FullName = opened?.DisplayName;
        (Phone, PhoneSource) = ContactField(card, m => m.Phone);
        (Email, EmailSource) = ContactField(card, m => m.Email);
        (Address, AddressSource) = ContactField(card, m => m.Address);
    }

    /// <summary>İletişim alanı ve kaynağı (<see cref="PersonFieldRule"/>): başka hesaptan geldiyse "(@hesap kaydından)".</summary>
    private static (string? Value, string? Source) ContactField(
        (PaymentPerson Person, IReadOnlyList<Customer> Members) card, Func<Customer, string?> field)
    {
        var (value, from) = PersonFieldRule.Pick(card.Person, card.Members, field);
        if (from is null) return (value, null);
        var member = card.Members.First(m => string.Equals(m.Id, from, StringComparison.Ordinal));
        return (value, $"({CustomerIdentityText.AtHandle(member)} kaydından)");
    }

    /// <summary>Kişinin etiketli açık kargo dosyası birden çoksa uyarı (spec 2026-12-21 §6): "Bu kişinin {n} açık kargo
    /// dosyası var ({Platform @a}: {adet} etiket, …). Bir sonraki kargo kararı hepsine birden uygulanır."; yoksa null.</summary>
    private string? OpenShipmentWarningOf(PaymentPerson person)
    {
        if (_shipments is null) return null;
        var open = _shipments.CountOpenByPerson(person);
        if (open <= 1) return null;

        var accounts = _shipmentService?.PoolAccounts(
            _shipments.GetAllOpenByPerson(person).Select(s => s.Id).ToList()) ?? [];
        var breakdown = accounts.Count == 0
            ? ""
            : " (" + string.Join(", ",
                accounts.Select(a => $"{CustomerIdentityText.AccountText(a)}: {a.LabelCount} etiket")) + ")";
        return $"Bu kişinin {open} açık kargo dosyası var{breakdown}. Bir sonraki kargo kararı hepsine birden uygulanır.";
    }

    internal void RefreshRecipientPays()
    {
        // Onay açıkken kişi tazelenmez: onayın kişisi gösterilen kişidir (iki kaldırma komutu da bunu denetler).
        if (_customerId is null || ClearRecipientPaysCommand.IsRunning || RemoveInvoiceCommand.IsRunning) return;
        try
        {
            if (!CheckBankScope()) return;
            ShowPerson(_customers.GetPaymentPersonForCard(_customerId));
            if (!RecipientPaysActive) RecipientPaysMessage = null;
        }
        catch (Exception ex)
        {
            _log?.LogDebug("Alıcı ödemeli işareti yenilenemedi ({ErrorType})", ex.GetType().Name);
        }
    }

    internal bool CheckBankScope()
    {
        if (!_bankScopeChanged && _isBankScopeCurrent?.Invoke() != false) return true;

        MarkBankScopeChanged();
        return false;
    }

    private void MarkBankScopeChanged()
    {
        _bankScopeChanged = true;
        RecipientPaysMessage = BankScopeChangedMessage;
    }

    private bool CanClearRecipientPays() => _drawers is not null && RecipientPaysActive;

    [RelayCommand(CanExecute = nameof(CanClearRecipientPays))]
    private async Task ClearRecipientPaysAsync()
    {
        if (_drawers is null || _customerId is null || !RecipientPaysActive) return;

        try
        {
            if (!CheckBankScope()) return;
            var displayed = _paymentPerson;
            var card = _customers.GetPaymentPersonForCard(_customerId);
            if (!CheckBankScope()) return;
            ShowPerson(card);
            var person = card.Person;
            // Hesaplar değiştiyse operatör önce güncel kartı görsün, bu tıklamayla onay açılmasın.
            if (displayed is null || !displayed.MemberIds.ToHashSet(StringComparer.Ordinal).SetEquals(person.MemberIds))
            {
                RecipientPaysMessage = RecipientPaysChangedMessage;
                return;
            }

            if (!person.RecipientPaysActive)
            {
                RecipientPaysMessage = null;
                return;
            }

            var confirmed = await ShowDrawerAsync("Alıcı ödemeli işaretini kaldır",
                drawer => Views.Drawers.MessageDrawer.ForConfirm(drawer,
                    "Bu kişinin bağlı hesaplarındaki alıcı ödemeli işareti kaldırılsın mı?", "Kaldır"));
            if (!confirmed || !ReferenceEquals(_paymentPerson, person) || !CheckBankScope()) return;

            var scopeCurrent = true;
            var writeGuard = _isBankScopeCurrentOnWrite;
            var cleared = _customers.TryClearRecipientPaysForPerson(person.LeasedId, person.Members,
                writeGuard is null ? null : write => scopeCurrent = writeGuard(write));
            if (!scopeCurrent)
            {
                MarkBankScopeChanged();
                return;
            }

            if (cleared)
                _log?.LogInformation("Alıcı ödemeli işareti kaldırıldı.");

            ShowPerson(_customers.GetPaymentPersonForCard(person.LeasedId));
            RecipientPaysMessage = cleared ? null : RecipientPaysChangedMessage;
        }
        catch (Exception ex)
        {
            _log?.LogWarning("Alıcı ödemeli işareti kaldırılamadı ({ErrorType})", ex.GetType().Name);
            RecipientPaysMessage = "İşaretin güncel durumu doğrulanamadı. Müşteri kartını yeniden açın.";
        }
    }

    private bool CanRemoveInvoice() => _drawers is not null && InvoiceLine is not null;

    /// <summary>
    /// "Şirket faturasını kaldır" (spec 2026-12-23 §8): onaydan sonra kişinin bütün canlı satırlarında bloğu damgalı boş
    /// yapar, senkronla bütün bilgisayarlara yayılır. Kart önce yeniden okunur: canlı üyelerin (Id, blok damgası) kümesi
    /// gösterilenden farklıysa onay açılmaz, kart güncel hâliyle gösterilir. Onaydan sonra küme yazma kilidi altında yeniden
    /// doğrulanır (<see cref="CustomerRepository.TryClearInvoiceForPerson"/>), sonra kart yeniden okunur. Banka kapsamı
    /// denetimi <see cref="ClearRecipientPaysAsync"/> gibi; kapsam düşünce ileti düğmenin yanında da görünür
    /// (<see cref="CheckInvoiceBankScope"/>). Form kaydı silinmez.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRemoveInvoice))]
    private async Task RemoveInvoiceAsync()
    {
        if (_drawers is null || _customerId is null || InvoiceLine is null) return;

        try
        {
            if (!CheckInvoiceBankScope()) return;
            var displayed = _invoiceMembers;
            var card = _customers.GetPaymentPersonForCard(_customerId);
            if (!CheckInvoiceBankScope()) return;
            ShowPerson(card);
            ShowInvoice(card);
            var expected = _invoiceMembers;
            // Hesaplar ya da blok değiştiyse operatör önce güncel kartı görsün, bu tıklamayla onay açılmasın.
            if (displayed.Count != expected.Count || !displayed.ToHashSet().SetEquals(expected))
            {
                InvoiceMessage = InvoiceChangedMessage;
                return;
            }

            if (InvoiceLine is null)
            {
                InvoiceMessage = null;
                return;
            }

            var person = card.Person;
            var confirmed = await ShowDrawerAsync("Şirket faturasını kaldır",
                drawer => Views.Drawers.MessageDrawer.ForConfirm(drawer,
                    "Bu kişinin şirket adına fatura bilgisi bütün hesaplarından kaldırılsın mı? "
                    + "Bundan sonraki faturalar kişinin kendi bilgileriyle kesilir.", "Kaldır"));
            if (!confirmed || !ReferenceEquals(_paymentPerson, person) || !CheckInvoiceBankScope()) return;

            var scopeCurrent = true;
            var writeGuard = _isBankScopeCurrentOnWrite;
            var cleared = _customers.TryClearInvoiceForPerson(person.LeasedId, expected,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                writeGuard is null ? null : write => scopeCurrent = writeGuard(write));
            if (!scopeCurrent)
            {
                MarkBankScopeChanged();
                InvoiceMessage = BankScopeChangedMessage;
                return;
            }

            if (cleared)
                _log?.LogInformation("Şirket faturası kaldırıldı.");

            var current = _customers.GetPaymentPersonForCard(person.LeasedId);
            ShowPerson(current);
            ShowInvoice(current);
            InvoiceMessage = cleared ? null : InvoiceChangedMessage;
        }
        catch (Exception ex)
        {
            _log?.LogWarning("Şirket faturası kaldırılamadı ({ErrorType})", ex.GetType().Name);
            InvoiceMessage = "Fatura bilgisinin güncel durumu doğrulanamadı. Müşteri kartını yeniden açın.";
        }
    }

    /// <summary>Kaldırmanın banka kapsamı denetimi (<see cref="CheckBankScope"/>): kapsam düşünce ileti
    /// "Şirket faturasını kaldır" düğmesinin yanında da görünür (<see cref="InvoiceMessage"/>). Düğme İletişim
    /// sekmesinde, <see cref="RecipientPaysMessage"/> özet alanının sonunda; ileti yalnız orada kalsaydı operatör
    /// tıklamanın sonucunu görmeyebilirdi.</summary>
    private bool CheckInvoiceBankScope()
    {
        if (CheckBankScope()) return true;
        InvoiceMessage = BankScopeChangedMessage;
        return false;
    }

    /// <summary>Kartın bakiye kimliği (server WpfCustomerProjection.Id): her zaman kişinin temsil satırı (spec 2026-12-21 §5,
    /// §6, A2b) — <c>GetPaymentPerson(id).OwnerId</c>, sahip kuralı: GUID'li ve sunucunun kabul edeceği satır, canlı ve
    /// telefonlu önce. Kart hangi satırdan açılırsa açılsın (A ya da B, arama, sohbet, kara liste) aynı bakiyeyi okur ve
    /// "Bakiye Ekle" aynı satıra yazar. Kişinin canlı ve gönderilebilir üyesi yoksa temsil satırı silinmiş bir üyedir ve
    /// Bakiye Ekle oraya yazar (bugünkü davranış, spec §5 istisnası). Sahip yoksa bugünkü gibi açılan GUID satırı; o da
    /// yoksa false: "server eşlemesi yok" metni — o satırlar sunucuya hiç ulaşmaz. Bakiye okuması ve "Bakiye Ekle" bu Id'yi
    /// kullanır. internal: testler temsil satırını doğrudan sınar.</summary>
    internal bool TryGetProjectionId(out Guid id)
    {
        id = Guid.Empty;
        if (_customerId is null) return false;
        var owner = _customers.GetPaymentPerson(_customerId).OwnerId;
        if (owner is not null && Guid.TryParseExact(owner, "N", out id)) return true;
        return Guid.TryParseExact(_customerId, "N", out id);
    }

    public async Task ReloadBalanceAsync()
    {
        if (!CheckBankScope()) return;

        // Sahip yedeği yerel DB okur (GetPaymentPerson). Load bunu ateşle-unut çağırır: istisna Task'ta yutulur,
        // kart "0,00 TL"de hatasız kalırdı — bugünkü hata metniyle gösterilir.
        bool mapped;
        Guid projectionId;
        try { mapped = TryGetProjectionId(out projectionId); }
        catch (Exception ex)
        {
            BalanceError = $"Bakiye yüklenemedi: {ex.Message}";
            BalanceLoaded = false;
            BalanceTransactions.Clear();
            return;
        }
        if (!CheckBankScope()) return;
        if (!mapped)
        {
            BalanceLoaded = false;
            BalanceError = "Bu müşteri server eşlemesi olmadığı için bakiye gösterilemiyor.";
            BalanceTransactions.Clear();
            OtherMemberBalances = null;
            return;
        }
        try
        {
            BalanceError = null;
            var resp = await _api.GetCustomerBalanceAsync(projectionId, take: 50, CancellationToken.None);
            if (!CheckBankScope()) return;
            BalanceAmount = resp.Balance.Balance;
            var tr = CultureInfo.GetCultureInfo("tr-TR");
            BalanceLabel = $"{resp.Balance.Balance.ToString("N2", tr)} TL";
            BalanceTransactions.Clear();
            foreach (var t in resp.Transactions)
                BalanceTransactions.Add(BalanceTransactionRow.FromDto(t));
            OtherMemberBalances = OtherMemberBalancesOf(resp, projectionId);
            BalanceLoaded = true;
        }
        catch (Exception ex)
        {
            BalanceError = $"Bakiye yüklenemedi: {ex.Message}";
            BalanceLoaded = false;
            OtherMemberBalances = null;
        }
    }

    /// <summary>
    /// "Diğer hesaplardaki bakiye" (spec 2026-12-21 §6, A2b): yalnız satır kipinde (<c>PoolMode == false</c>) bakiyesi
    /// gösterilen satır (<paramref name="shown"/>, temsil satırı) dışındaki sıfır olmayan üye bakiyeleri, sunucunun
    /// sırasıyla. Silinmiş üye "(silinmiş hesap)", yerelde bulunmayan "(bilinmeyen hesap)". Havuz kipinde, alan yoksa
    /// (eski sunucu <c>Members</c>'ı iki kipte de döner ve kipi söylemez; havuz kipinde üye bakiyeleri gösterilen toplamın
    /// içindedir, satır onları toplamın üstüne eklenmiş gibi gösterirdi) ya da listelenecek üye yoksa null: bugünkü kart.
    /// </summary>
    private string? OtherMemberBalancesOf(
        OrderDeck.Licensing.Api.Models.CustomerBalanceDetailsResponse resp, Guid shown)
    {
        if (resp.PoolMode != false || resp.Members is not { Length: > 0 } members) return null;
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        var parts = members
            .Where(m => m.WpfCustomerId != shown && m.Balance != 0m)
            .Select(m => $"{MemberAccountText(m.WpfCustomerId.ToString("N"), m.Purged)} {m.Balance.ToString("N2", tr)} TL")
            .ToList();
        return parts.Count == 0 ? null : "Diğer hesaplardaki bakiye: " + string.Join(" · ", parts);
    }

    /// <summary>Üyenin hesap metni, kartın son açılışındaki satırlardan (<see cref="CustomerIdentityText.AccountText(PoolAccount)"/>
    /// kuralı). Sunucunun "N" hex Id'si yerel Id'yle harf duyarsız eşlenir.</summary>
    private string MemberAccountText(string id, bool purged)
    {
        var person = _paymentPerson;
        if (purged || person?.Members.Any(m => m.Purged && string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)) == true)
            return CustomerIdentityText.PurgedAccountText;
        var c = _cardMembers.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
        return c is null
            ? CustomerIdentityText.UnknownAccountText
            : CustomerIdentityText.AccountText(new PoolAccount(c.Id, c.Platform, c.Username, c.DisplayName, c.FullName,
                Purged: false, 0));
    }

    [RelayCommand]
    private async Task AddBalanceAsync()
    {
        if (!TryGetProjectionId(out var projectionId))
        {
            MessageBox.Show(
                "Bu müşteri server eşlemesi olmadığı için bakiye eklenemez. "
                + "Müşteri Sipariş app'ı üzerinden bağlanınca aktif olur.",
                "Bakiye", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_drawers is null) return;   // yalnız testte; bkz. alanın notu

        var label = Display;
        Views.Drawers.AddBalanceDrawer? view = null;
        var ok = await ShowDrawerAsync("Bakiye Ekle",
            d => view = Views.Drawers.AddBalanceDrawer.Create(d, _api, projectionId, label));

        if (ok && view!.Saved)
            await ReloadBalanceAsync();
    }

    /// <summary>Re-reads labels from storage and rebuilds the bound collection.
    /// Called after Load and after every cancel/uncancel command.</summary>
    private void ReloadLabels()
    {
        if (_customerId is null) return;

        // U12: pencere açıkken kayıt yerel taşımayla asıl kayda geçmiş olabilir — etiketleri de
        // oraya taşındı. Eski Id'yle okunan liste boş görünürdü.
        _customerId = _customers.ResolveId(_customerId);

        Labels.Clear();
        SelectedLabels.Clear();

        // Kişi kapsamı (spec 2026-12-21 §6): kişinin bütün hesaplarının etiketleri (History; gruplu kişide silinmiş
        // üyeninkiler de, "(silinmiş hesap)" diye). Birden çok hesapta satır hesabı gösterir.
        var person = _customers.GetPerson(_customerId);
        ShowLabelAccounts = person.IsGrouped;

        // Scope: when an auction stream is currently active, show only the labels
        // this customer added during THIS stream — the auctioneer's most common
        // mid-stream task is correcting orders just placed, not auditing history.
        // When no stream is active (between sessions) fall back to the full
        // lifetime view so support / ops can still inspect the past.
        var active = _sessions.GetActive();
        IReadOnlyList<CustomerLabelRow> rows;
        if (active is not null)
        {
            rows = _labels.GetByPersonAndSession(person, active.Id);
            LabelsSectionTitle = "Bu yayındaki etiketler";
        }
        else
        {
            rows = _labels.GetByPerson(person);
            LabelsSectionTitle = "Tüm etiketler";
        }

        foreach (var l in rows) Labels.Add(l);
    }

    [RelayCommand]
    private void SaveNotes()
    {
        if (_customerId is null) return;
        try
        {
            _customers.UpdateNotes(_customerId, NotesEdit);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Notlar kaydedilemedi: {ex.Message}",
                "Hata", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Sebep çekmecesini açar; onaylanırsa seçili (henüz iptal edilmemiş)
    /// satırları soft-cancel'lar ve listeyi tazeler.
    ///
    /// Faz 3'te senkron olmaktan çıktı: çekmece bloklamıyor, kapanışı await
    /// ediliyor. Üretilen komut adı değişmedi (toolkit "Async" ekini atıyor),
    /// XAML bağlaması aynı kaldı.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelSelected))]
    private async Task CancelSelectedAsync()
    {
        if (_drawers is null) return;   // yalnız testte; bkz. alanın notu

        var targets = SelectedLabels.Where(l => !l.IsCancelled).Select(l => l.Id).ToList();
        if (targets.Count == 0) return;

        Views.Drawers.CancelLabelDrawer? view = null;
        var ok = await ShowDrawerAsync("Etiket İptali",
            d => view = Views.Drawers.CancelLabelDrawer.Create(d));
        if (!ok) return;

        var reason = view!.SelectedReasonCode;
        if (string.IsNullOrEmpty(reason)) return;

        await CancelLabelsAsync(targets, reason);
    }

    /// <summary>
    /// İptalin çekirdeği (sebep seçildikten sonra): yönlendiriciden geçer (spec 2026-10-13 §5.3 "Müşteri kartı") — mod
    /// Off'ta bugünkü <see cref="LabelService.Cancel"/>, mod On'da devredilmiş yayının etiketi komutla, karışık seçim
    /// bölünür. Uygulanamayanlar ve sebebi satır içi (<see cref="LabelsMessage"/>); kargolanmış sipariş iptal edildiyse
    /// aynı satırda bir kez fiziksel iade uyarısı (<see cref="ShippedCancelNotice"/>, G18). İptal edilen her etiketin
    /// yedeği varsa yedek çekmecesi açılır — komutla iptal edilende de, yerel aynadaki satırlarla.
    /// </summary>
    internal async Task CancelLabelsAsync(IReadOnlyList<string> targets, string reason)
    {
        try
        {
            var result = await _editor.CancelAsync(targets, reason);
            // G18: kargolanmış sipariş iptal edildiyse fiziksel iade uyarısı, sorunla aynı satırda.
            var shipped = ShippedCancelNotice.For(_labels, result);
            ReloadLabels();
            LabelsMessage = shipped is null ? result.ProblemText
                : result.ProblemText is { } problem ? $"{shipped} {problem}" : shipped;
            RefreshOffBroadcastSaleAvailability();   // m2: komutun sonucu bağlantı ölçüsünü değiştirmiş olabilir
            if (_drawers is null) return;   // yalnız testte; bkz. alanın notu

            // For each cancelled label that has backups, surface the transfer
            // drawer so the operator can promote a backup to a new label.
            // Multi-select cancels open the drawer sequentially — her biri
            // kapanmadan sıradaki açılmıyor, çünkü await yığının üstündeki
            // çekmecenin kapanmasını bekliyor. Pratikte nadir: olağan iptal
            // tek satır.
            foreach (var labelId in result.Applied)
            {
                var backups = _labelService.GetBackups(labelId);
                if (backups.Count == 0) continue;

                var parent = _labels.GetById(labelId);
                if (parent is null) continue;

                await ShowDrawerAsync(
                    $"'{CustomerIdentity.HandleOf(parent.Platform, parent.Username, parent.DisplayName)}' yedekleri ({backups.Count})",
                    d => Views.Drawers.BackupTransferDrawer.Create(
                        d, _labelService, parent, backups, BackupConfirmed, _editor));
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"İptal başarısız: {ex.Message}",
                "Hata", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>İptali geri alma; yönlendiriciden geçer (<see cref="CancelLabelsAsync"/> gibi). Mod Off'ta bugünkü gibi
    /// eşzamanlı biter.</summary>
    [RelayCommand(CanExecute = nameof(CanUncancelSelected))]
    private async Task UncancelSelectedAsync()
    {
        var targets = SelectedLabels.Where(l => l.IsCancelled).Select(l => l.Id).ToList();
        if (targets.Count == 0) return;
        try
        {
            var result = await _editor.UncancelAsync(targets);
            ReloadLabels();
            LabelsMessage = result.ProblemText;
            RefreshOffBroadcastSaleAvailability();   // m2: komutun sonucu bağlantı ölçüsünü değiştirmiş olabilir
        }
        catch (Exception ex)
        {
            MessageBox.Show($"İptal geri alınamadı: {ex.Message}",
                "Hata", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private bool CanCancelSelected() => SelectedLabels.Any(l => !l.IsCancelled) && CancelBlockedReason is null;
    private bool CanUncancelSelected() => SelectedLabels.Any(l => l.IsCancelled) && UncancelBlockedReason is null;

    // ── "Ürün ekle": yayın dışı satış (plan 2026-12-18 W06; tasarım §6 "Masaüstü ekranları") ──────────────────
    //
    // Satırların yazıcısı sunucudur: mod Off'ta (ve yalnız yerel düzenleyicide) düğme hiç görünmez, toplu iptal bugünkü
    // yerel yolla sürer. Mod On'da sunucu yayın dışı satışı henüz açmadıysa ya da kullanılamıyorsa düğme pasiftir,
    // sebep araç ipucundadır. Çekmece yerel katalog kopyasında arar ve add-sale'ı yönlendiriciden gönderir. Masaüstü
    // kartında iade düğmesi yok (PM kararı): iade yalnız panelde.

    private const string OffBroadcastSaleAddedMessage =
        "Yayın dışı satış eklendi. Etiket sağ paneldeki \"Yayın dışı\" listesinden basılır.";

    /// <summary>m3 (PM kararı): canlı yayın sürerken kart yalnız bu yayının etiketlerini gösterir, "Yayın dışı" listesi
    /// yayın bitene kadar açılmaz; metin etiketin ne zaman basılacağını söyler.</summary>
    private const string OffBroadcastSaleAddedDuringStreamMessage =
        "Yayın dışı satış eklendi. Etiket yayın bitince sağ paneldeki \"Yayın dışı\" listesinden basılır.";

    /// <summary>"Ürün ekle" görünür mü: mod On ve katalog kopyası ile çekmece verilmiş.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddOffBroadcastSaleCommand))]
    private bool _isAddOffBroadcastSaleVisible;

    /// <summary>"Ürün ekle" pasifse sebebi (araç ipucu): sunucu yayın dışı satışı henüz açmadı ya da kullanılamıyor.
    /// Görünmezken null.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddOffBroadcastSaleCommand))]
    private string? _addOffBroadcastSaleBlockedReason;

    /// <summary>Açık "Ürün ekle" çekmecesinin içeriği; kapalıyken null.</summary>
    internal OffBroadcastSaleViewModel? OffBroadcastSale { get; private set; }

    /// <summary>Satış turunun bitişi (m2): DI verir; verilmezse "Ürün ekle" yalnız açılışta ve kartın kendi işlemlerinden
    /// sonra okunur.</summary>
    private readonly SalesChangesPullService? _salesPull;

    /// <summary>İzleme başladığında çağıranın bağlamı (uygulamada arayüz iş parçacığı); null ise doğrudan okunur.</summary>
    private SynchronizationContext? _salesWatchContext;

    private bool _watchingSales;

    /// <summary>
    /// Kart açıkken (çekmece yüklüyken; m2) her satış turunun bitişinde (<see cref="SalesChangesPullService.TourCompleted"/>)
    /// "Ürün ekle" ve seçili satırların "İptal"/"İptali Geri Al"ı yeniden okunur: tur <c>sales/state</c>'i (sunucunun
    /// yayın dışı satışı açması, kip) ve bağlantıyı yeniler. Tur arka planda biter; okuma bu çağrının bağlamına taşınır. Kart kapanınca <see cref="StopSalesStateWatch"/>.
    /// </summary>
    internal void StartSalesStateWatch()
    {
        if (_salesPull is null || _watchingSales) return;
        _salesWatchContext = SynchronizationContext.Current;
        _watchingSales = true;
        _salesPull.TourCompleted += OnSalesTourCompleted;
    }

    /// <summary>Kart kapandı: tur bitişi artık okunmaz.</summary>
    internal void StopSalesStateWatch()
    {
        if (_salesPull is null || !_watchingSales) return;
        _salesPull.TourCompleted -= OnSalesTourCompleted;
        _watchingSales = false;
    }

    private void OnSalesTourCompleted(object? sender, EventArgs e)
    {
        void Apply()
        {
            if (!_watchingSales) return;
            try
            {
                RefreshOffBroadcastSaleAvailability();
                // Yayın dışı satış yalnız karttan iptal edilir: çevrimdışıyken seçilen satırın "İptal"i bağlantı
                // dönünce seçim yenilenmeden açılsın.
                RefreshEditAvailability();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.LogWarning(ex, "Yayın dışı satış: kart düğmelerinin durumu tazelenemedi; sonraki turda yeniden");
            }
        }

        if (_salesWatchContext is { } context) context.Post(_ => Apply(), null);
        else Apply();
    }

    /// <summary>Kip ve hazır bilgisi yalnız bellekten ve yerel kipten okunur (ağa gitmez). Açılışta, kartın komutlarından
    /// sonra (bağlantı ölçüsü komut sonucuyla değişir) ve kart açıkken her satış turunun bitişinde
    /// (<see cref="StartSalesStateWatch"/>).</summary>
    private void RefreshOffBroadcastSaleAvailability()
    {
        var reason = _editor.OffBroadcastSaleBlockedReason;
        IsAddOffBroadcastSaleVisible = _catalog is not null && _drawers is not null
            && reason != SalesCommandMessages.OffBroadcastSaleModeOff;
        AddOffBroadcastSaleBlockedReason = IsAddOffBroadcastSaleVisible ? reason : null;
    }

    private bool CanAddOffBroadcastSale() =>
        IsAddOffBroadcastSaleVisible && AddOffBroadcastSaleBlockedReason is null && _customerId is not null;

    /// <summary>"Ürün ekle" çekmecesini açar. Satış yazılınca kartın etiket listesi yenilenir; çekmece kapanınca
    /// düğmenin durumu yeniden okunur.</summary>
    [RelayCommand(CanExecute = nameof(CanAddOffBroadcastSale))]
    private async Task AddOffBroadcastSaleAsync()
    {
        // Kart açıkken kip ya da bağlantı değişmiş olabilir: tıklama anında yeniden oku.
        RefreshOffBroadcastSaleAvailability();
        if (!CanAddOffBroadcastSale() || _catalog is null || _drawers is null || _customerId is null) return;

        _customerId = _customers.ResolveId(_customerId);
        // Satış kişinin satış hesabına yazılır (spec 2026-12-21 §7.2): bir üyede sonucu bilinmeyen satış varsa o üye
        // (yönlendiricinin tek bekleyen satış koruması kişi genelinde çalışsın), değilse son etiketi en yeni canlı ve
        // gönderilebilir üye. Çekmece hesabı yazar.
        var person = _customers.GetPerson(_customerId);
        var saleCustomerId = SaleAccountRule.Pick(person, _labels.GetLastAddedAtByCustomer(person),
            _editor.UnresolvedSaleCustomerOf(person));
        var sale = new OffBroadcastSaleViewModel(saleCustomerId, _catalog, _editor, _log,
            CustomerIdentityText.AccountText(_customers, saleCustomerId));
        sale.LabelsAdded += (_, _) =>
        {
            ReloadLabels();
            LabelsMessage = _sessions.GetActive() is null
                ? OffBroadcastSaleAddedMessage
                : OffBroadcastSaleAddedDuringStreamMessage;
        };
        OffBroadcastSale = sale;
        try
        {
            await ShowDrawerAsync("Ürün ekle", d => Views.Drawers.OffBroadcastSaleDrawer.Create(d, sale));
        }
        finally
        {
            if (ReferenceEquals(OffBroadcastSale, sale)) OffBroadcastSale = null;
            RefreshOffBroadcastSaleAvailability();
        }
    }
}

/// <summary>UI row tipi — server BalanceTransactionDto'sundan map'lenir.</summary>
public sealed class BalanceTransactionRow
{
    public Guid Id { get; init; }
    public decimal Amount { get; init; }
    public string Kind { get; init; } = "";
    public string KindLabel { get; init; } = "";
    public string AmountLabel { get; init; } = "";
    public bool IsPositive { get; init; }
    public string? Reason { get; init; }
    public string CreatedAtLabel { get; init; } = "";

    public static BalanceTransactionRow FromDto(OrderDeck.Licensing.Api.Models.CustomerBalanceTransactionDto t)
    {
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        return new BalanceTransactionRow
        {
            Id = t.Id,
            Amount = t.Amount,
            Kind = t.Kind,
            KindLabel = LabelOf(t.Kind),
            AmountLabel = (t.Amount > 0 ? "+" : "") + t.Amount.ToString("N2", tr) + " TL",
            IsPositive = t.Amount > 0,
            Reason = t.Reason,
            CreatedAtLabel = t.CreatedAt.LocalDateTime.ToString("dd.MM.yyyy HH:mm", tr),
        };
    }

    private static string LabelOf(string kind) => kind switch
    {
        "refund-full" => "Hatalı ürün iadesi",
        "refund-net" => "Müşteri iadesi (kargo düşülmüş)",
        "purchase-deduction" => "Ödemede kullanıldı",
        "manual-adjustment" => "Manuel ayar",
        "reversal" => "İptal edildi",
        "bank-overpayment" => "Havale fazlası",
        _ => kind,
    };
}
