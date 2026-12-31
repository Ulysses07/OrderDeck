using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using OrderDeck.App.Formatting;
using OrderDeck.Shared.Sales;

namespace OrderDeck.App.ViewModels;

public sealed record ShipmentSelectionInput(
    int? StepVersion, decimal Payment, ShipmentSelectionShipping Shipping,
    IReadOnlyList<ShipmentSelectionStream> Streams, IReadOnlyList<ShipmentSelectionOrder> Orders,
    ShipmentSelectionPreMark? PreMarked = null, decimal? ShortBy = null,
    ShipmentSelectionPrefix? OldestPrefix = null, ShipmentSelectionLastStream? LastStream = null);

public sealed record ShipmentSelectionShipping(decimal? Threshold, decimal? Fee, bool RecipientPays);
public sealed record ShipmentSelectionStream(Guid Id, DateTimeOffset StartedAt, bool Live);

/// <param name="WaitsForRelease">Kendi canlı yayınını hemen bağlayabilen çağıran false verir. Boşsa canlılık işareti kullanılır.</param>
/// <param name="Account">Siparişin hesabının metni (spec 2026-12-21 §9.2, "Platform @hesap"; silinmişte "(silinmiş hesap)").
/// Elle gir'de yerel müşteriden, banka adımında sunucunun tanıtıcısından (yoksa yerel müşteriden); boşsa gösterilmez.</param>
/// <param name="CustomerId">Satırın müşteri anahtarı (Elle gir'de etiketin, banka adımında adayın).</param>
public sealed record ShipmentSelectionOrder(
    Guid Id, int Version, Guid StreamId, string Platform, string? Code, decimal Price,
    bool IsShippingFee = false, bool InRequest = false, bool UnallocatedRequest = false,
    bool PaidRequest = false, bool Blocked = false, bool Live = false,
    bool? WaitsForRelease = null, string? BlockedReason = null,
    string? Account = null, string? CustomerId = null) : IShippingPreMarkOrder;

public sealed record ShipmentSelectionPreMark(string Kind, IReadOnlyList<Guid> OrderIds);
public sealed record ShipmentSelectionPrefix(int OrderCount, decimal ProductTotal, decimal Fee);
public sealed record ShipmentSelectionLastStream(Guid StreamId, decimal ProductTotal, decimal Fee, decimal Difference);
public sealed record ShipmentSelectionDecision(string Value, string Label);
public sealed record ShipmentSelectionOrderToken(Guid Id, int Version);
public sealed record ShipmentSelectionResult(
    string Decision, bool CloseWithoutAttach, int? StepVersion, IReadOnlyList<ShipmentSelectionOrderToken> Orders);

public sealed class ShipmentOrderSelectionRow : ObservableObject
{
    private bool _isSelected;

    internal ShipmentOrderSelectionRow(ShipmentSelectionOrder order, ShipmentSelectionStream? stream, bool marked)
    {
        Order = order;
        IsLive = order.Live || stream?.Live == true;
        CanSelect = !order.Blocked && stream is not null;
        BlockedNotice = CanSelect ? null : order.BlockedReason ??
            (order.Blocked ? "Bu satırın kargo adımı ayrı" : "Yayın bilgisi eksik");
        _isSelected = CanSelect && marked;
    }

    public ShipmentSelectionOrder Order { get; }
    public bool CanSelect { get; }
    public bool IsLive { get; }
    internal bool WaitsForRelease => Order.WaitsForRelease ?? IsLive;
    internal bool CountsAsProduct => ShippingRules.CountsAsProduct(Order);
    public string? BlockedNotice { get; }
    /// <summary>Satırın hesabı (<see cref="ShipmentSelectionOrder.Account"/>).</summary>
    public string? AccountText => Order.Account;
    public string? RequestLabel => Order.InRequest ? "İstekte" : null;
    public string? PaidLabel => !CanSelect && Order.PaidRequest ? "Ödenmiş" : null;

    public string OrderLabel
    {
        get
        {
            var platform = Order.Platform.ToLowerInvariant() switch
            {
                "instagram" => "Instagram",
                "tiktok" => "TikTok",
                "youtube" => "YouTube",
                _ => Order.Platform,
            };
            var label = string.IsNullOrWhiteSpace(Order.Code) ? platform : $"{platform} · {Order.Code}";
            return Order.IsShippingFee ? $"{label} · Kargo ücreti" : label;
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, CanSelect && value);
    }
}

public sealed class ShipmentOrderSelectionGroup : ObservableObject
{
    private string _toggleLabel = "Yayını seç";

    internal ShipmentOrderSelectionGroup(Guid streamId, ShipmentSelectionStream? stream,
        ICollection<ShipmentOrderSelectionRow> rows)
    {
        StreamId = streamId;
        StartedAt = stream?.StartedAt.LocalDateTime;
        IsLive = rows.Any(row => row.IsLive);
        WaitsForRelease = rows.Any(row => row.WaitsForRelease);
        Products = Array.AsReadOnly(rows.Where(row => row.CountsAsProduct && row.CanSelect).ToArray());
        PaidRequests = Array.AsReadOnly(rows.Where(row => row.Order.PaidRequest && !row.Order.IsShippingFee && row.CanSelect).ToArray());
        BlockedOrders = Array.AsReadOnly(rows.Where(row => !row.CanSelect && !row.Order.IsShippingFee).ToArray());
        ShippingFees = Array.AsReadOnly(rows.Where(row => row.Order.IsShippingFee).ToArray());
        SelectableRows = rows.Where(row => row.CanSelect).ToArray();

        var counted = rows.Where(row => row.CountsAsProduct).ToArray();
        ProductCount = counted.Length;
        ProductTotal = counted.Sum(row => row.Order.Price);
    }

    public Guid StreamId { get; }
    public DateTime? StartedAt { get; }
    public bool IsLive { get; }
    public bool WaitsForRelease { get; }
    public bool ShowLiveBadge => IsLive && !WaitsForRelease;
    public int ProductCount { get; }
    public decimal ProductTotal { get; }
    public IReadOnlyList<ShipmentOrderSelectionRow> Products { get; }
    public IReadOnlyList<ShipmentOrderSelectionRow> PaidRequests { get; }
    public IReadOnlyList<ShipmentOrderSelectionRow> BlockedOrders { get; }
    public IReadOnlyList<ShipmentOrderSelectionRow> ShippingFees { get; }
    internal IReadOnlyList<ShipmentOrderSelectionRow> SelectableRows { get; }
    public bool CanToggle => SelectableRows.Count > 0;
    public string ToggleLabel => _toggleLabel;

    internal void RefreshToggleLabel() => SetProperty(ref _toggleLabel,
        CanToggle && SelectableRows.All(row => row.IsSelected) ? "Yayın seçimini kaldır" : "Yayını seç", nameof(ToggleLabel));
}

/// <summary>Açılış adaylarından bir seçim ve ücret önizlemesi üretir. Kararı kapatan çağıran işler.</summary>
public sealed class ShipmentOrderSelectionViewModel : ObservableObject
{
    private readonly int? _stepVersion;
    private readonly ShipmentSelectionShipping _shipping;
    private readonly ShipmentOrderSelectionRow[] _selectableRows;
    private bool _changingSelection;
    private int _selectedCount;
    private decimal _productTotal;
    private decimal _shippingFee;
    private decimal _difference;
    private bool _hasReleasePending;
    private bool _hasUnallocatedRequest;
    private ShipmentSelectionResult? _result;

    /// <param name="localAddressKey">Satırın müşteri anahtarından yerel adres anahtarı
    /// (<see cref="AddressWarningText.LocalAddressKey"/>); verilmezse kırmızı adres satırı yok.</param>
    public ShipmentOrderSelectionViewModel(ShipmentSelectionInput input,
        IReadOnlyList<ShipmentSelectionDecision> allowedDecisions,
        ShipmentSelectionDecision? closeWithoutAttach = null, bool stale = false,
        Func<string, string?>? localAddressKey = null)
    {
        _stepVersion = input.StepVersion;
        _shipping = input.Shipping;
        Payment = input.Payment;
        IsStale = stale;
        ShortBy = input.ShortBy;
        OldestPrefix = input.OldestPrefix;
        LastStream = input.LastStream;
        AllowedDecisions = Array.AsReadOnly(allowedDecisions.ToArray());
        CloseWithoutAttach = closeWithoutAttach;

        var streams = input.Streams.DistinctBy(stream => stream.Id).ToDictionary(stream => stream.Id);
        var marks = stale ? null : input.PreMarked;
        var markedIds = marks?.OrderIds.ToHashSet();
        var orders = input.Orders.DistinctBy(order => order.Id)
            .GroupBy(order => order.StreamId)
            .OrderByDescending(group => streams.GetValueOrDefault(group.Key)?.StartedAt)
            .ThenByDescending(group => group.Key);
        var groups = new List<ShipmentOrderSelectionGroup>();
        foreach (var group in orders)
        {
            var stream = streams.GetValueOrDefault(group.Key);
            var rows = group.Select(order => new ShipmentOrderSelectionRow(order, stream, markedIds?.Contains(order.Id) == true))
                .ToArray();
            groups.Add(new ShipmentOrderSelectionGroup(group.Key, stream, rows));
        }

        Groups = groups.AsReadOnly();
        AccountBreakdown = BreakdownOf(input.Orders.DistinctBy(order => order.Id));
        AddressWarning = AccountBreakdown is null || localAddressKey is null
            ? null
            : AddressWarningOf(input.Orders.DistinctBy(order => order.Id), localAddressKey);
        _selectableRows = Groups.SelectMany(group => group.SelectableRows).ToArray();
        foreach (var row in _selectableRows)
        {
            row.PropertyChanged += (_, change) =>
            {
                if (!_changingSelection && change.PropertyName == nameof(ShipmentOrderSelectionRow.IsSelected))
                    RefreshSelection();
            };
        }

        RefreshSelection();
        if (_selectedCount > 0)
        {
            PreMarkNotice = marks?.Kind switch
            {
                "request" => "Ödeme isteğindeki siparişler",
                "single-stream" => "Ödenmemişlerin hepsi bu yayında",
                _ => null,
            };
        }
    }

    public IReadOnlyList<ShipmentOrderSelectionGroup> Groups { get; }

    /// <summary>Listedeki siparişler (kargo ücreti hariç) birden çok hesaptan geliyorsa döküm (spec 2026-12-21 §9.2):
    /// "Bu kolide {n} hesabın etiketi var: {hesap} {adet} · …." — tek hesapta ya da hesap bilinmiyorsa null.</summary>
    public string? AccountBreakdown { get; }

    /// <summary>Kırmızı adres satırı (spec 2026-12-21 §9.2, A5; <see cref="AddressWarningText"/>): dökümün hemen altında,
    /// yalnız döküm görünürken ve listedeki siparişlerin (kargo ücreti hariç) hesaplarının yerel adresleri farklıyken.
    /// Yerelde silinmiş, yerelde olmayan ya da anahtarı boş müşteri karşılaştırmaya girmez.</summary>
    public string? AddressWarning { get; }
    public IReadOnlyList<ShipmentSelectionDecision> AllowedDecisions { get; }
    public ShipmentSelectionDecision? CloseWithoutAttach { get; }
    public bool IsStale { get; }
    public string? PreMarkNotice { get; }
    public decimal? ShortBy { get; }
    public ShipmentSelectionPrefix? OldestPrefix { get; }
    public ShipmentSelectionLastStream? LastStream { get; }
    // Sunucu bu satırı yalnız ürün ve kargo toplamı ödemeye eşitse döndürür.
    public string? OldestPrefixText => OldestPrefix is { } prefix
        ? $"En eski siparişler: {Lira(prefix.ProductTotal + prefix.Fee)}, ödemeyle aynı" : null;
    public string? LastStreamText => LastStream is { } last
        ? $"Son yayın: {Lira(last.ProductTotal + last.Fee)}, {CompareWithPayment(last.Difference)}" : null;
    public decimal Payment { get; }
    public decimal ProductTotal => _productTotal;
    public decimal ShippingFee => _shippingFee;
    public decimal Difference => _difference;
    public bool HasReleasePending => _hasReleasePending;
    public bool HasUnallocatedRequest => _hasUnallocatedRequest;

    public bool CanToggleAll => _selectableRows.Length > 0;
    public bool HasSelection => _selectedCount > 0;
    public bool AreAllSelected => CanToggleAll && _selectedCount == _selectableRows.Length;
    public string ToggleAllLabel => AreAllSelected ? "Tüm seçimi kaldır" : "Hepsini seç";
    private bool _observationStale;
    internal bool ObservationStale
    {
        get => _observationStale;
        set
        {
            if (SetProperty(ref _observationStale, value)) OnPropertyChanged(nameof(CanSubmit));
        }
    }
    public bool CanSubmit => !ObservationStale && HasSelection && AllowedDecisions.Count > 0 && Result is null;
    public ShipmentSelectionResult? Result => _result;

    private static string? BreakdownOf(IEnumerable<ShipmentSelectionOrder> orders)
        => AccountBreakdownText.Of(orders
            .Where(order => !order.IsShippingFee && order.Account is not null)
            .GroupBy(order => order.CustomerId ?? order.Account, StringComparer.Ordinal)
            .Select(group => (group.First().Account!, group.Count()))
            .ToList());

    private static string? AddressWarningOf(IEnumerable<ShipmentSelectionOrder> orders,
        Func<string, string?> localAddressKey)
        => AddressWarningText.Of(orders
            .Where(order => !order.IsShippingFee && !string.IsNullOrEmpty(order.CustomerId))
            .GroupBy(order => order.CustomerId!, StringComparer.Ordinal)
            .Select(group => ((string?)group.Key, group.Count()))
            .ToList(), localAddressKey);

    private static string Lira(decimal amount) => amount.ToString("#,0.##", CultureInfo.GetCultureInfo("tr-TR")) + " ₺";

    // Sunucunun farkı ödeme eksi toplam. Burada toplamı ödemeyle karşılaştırıyoruz.
    private static string CompareWithPayment(decimal difference) => difference switch
    {
        0 => "ödemeyle aynı",
        < 0 => $"ödemeden {Lira(-difference)} fazla",
        _ => $"ödemeden {Lira(difference)} az"
    };

    internal void ToggleAll() => Toggle(_selectableRows);

    internal void ToggleGroup(ShipmentOrderSelectionGroup group) => Toggle(group.SelectableRows);

    internal void WaitForObservation()
    {
        ObservationStale = true;
        _result = null;
        OnPropertyChanged(nameof(CanSubmit));
    }

    internal bool TrySubmit(ShipmentSelectionDecision decision)
    {
        if (!CanSubmit || !AllowedDecisions.Contains(decision)) return false;

        var selected = _selectableRows.Where(row => row.IsSelected)
            .Select(row => new ShipmentSelectionOrderToken(row.Order.Id, row.Order.Version)).ToArray();
        _result = new ShipmentSelectionResult(decision.Value, false, _stepVersion, Array.AsReadOnly(selected));
        OnPropertyChanged(nameof(CanSubmit));
        return true;
    }

    internal bool TryCloseWithoutAttach()
    {
        if (HasSelection || Result is not null || CloseWithoutAttach is not { } decision) return false;

        _result = new ShipmentSelectionResult(decision.Value, true, _stepVersion, []);
        OnPropertyChanged(nameof(CanSubmit));
        return true;
    }

    private void Toggle(IReadOnlyList<ShipmentOrderSelectionRow> rows)
    {
        var select = rows.Any(row => !row.IsSelected);
        _changingSelection = true;
        try
        {
            foreach (var row in rows)
                row.IsSelected = select;
        }
        finally
        {
            _changingSelection = false;
            RefreshSelection();
        }
    }

    private void RefreshSelection()
    {
        var selected = _selectableRows.Where(row => row.IsSelected).ToArray();
        var products = selected.Where(row => row.CountsAsProduct).ToArray();
        var total = products.Sum(row => row.Order.Price);
        var fee = products.Length == 0 ? 0m : ShippingRules.FeeToRequest(_shipping.Threshold, _shipping.Fee, total, _shipping.RecipientPays);

        SetProperty(ref _productTotal, total, nameof(ProductTotal));
        SetProperty(ref _shippingFee, fee, nameof(ShippingFee));
        SetProperty(ref _difference, Payment - total - fee, nameof(Difference));
        SetProperty(ref _hasReleasePending, selected.Any(row => row.WaitsForRelease), nameof(HasReleasePending));
        SetProperty(ref _hasUnallocatedRequest, selected.Any(row => row.Order.UnallocatedRequest), nameof(HasUnallocatedRequest));
        foreach (var group in Groups)
            group.RefreshToggleLabel();

        if (_selectedCount == selected.Length) return;
        _selectedCount = selected.Length;
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(AreAllSelected));
        OnPropertyChanged(nameof(ToggleAllLabel));
        OnPropertyChanged(nameof(CanSubmit));
    }
}
