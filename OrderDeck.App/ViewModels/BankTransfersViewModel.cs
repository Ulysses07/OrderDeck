using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OrderDeck.App.Services.Sync;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

public enum BankTransferLane { Awaiting, Unmatched, Dismissed, Approved }

/// <summary>Açık Havaleler sekmesinin satırları. Yaşam döngüsü ve komutlar UI iş parçacığından çağrılır.</summary>
public sealed partial class BankTransfersViewModel : ObservableObject
{
    private readonly Func<BankStateObservation?> _getObservation;
    private readonly Func<BankStateObservation, string, string?, CancellationToken,
        Task<BankApiResult<BankTransferPage>>> _readPage;
    private readonly ObservableCollection<BankTransferItem> _rows = [];
    private readonly HashSet<Guid> _seen = [];

    private readonly record struct Scope(Guid LicenseId, long LicenseGeneration, Guid AccountId, long AuthGeneration,
        Guid ReplicaId)
    {
        public Scope(BankStateObservation observed) : this(observed.LicenseId, observed.LicenseGeneration,
            observed.AccountId, observed.AuthGeneration, observed.ReplicaId) { }
    }

    private bool _active;
    private Scope? _scope;
    private long _selectionGeneration;
    private CancellationTokenSource? _read;
    private BankStateObservation? _lastPageObservation;
    private string? _nextCursor;

    public BankTransfersViewModel(Func<BankStateObservation?> getObservation,
        Func<BankStateObservation, string, string?, CancellationToken, Task<BankApiResult<BankTransferPage>>> readPage)
    {
        _getObservation = getObservation;
        _readPage = readPage;
        Rows = new ReadOnlyObservableCollection<BankTransferItem>(_rows);
    }

    public ReadOnlyObservableCollection<BankTransferItem> Rows { get; }
    public BankShippingStepsViewModel? ShippingSteps { get; internal set; }
    internal Func<BankTransferItem, BankStateObservation, Func<bool>, Task>? ShowDetailsAsync { get; set; }
    internal event Action? SelectionContextChanged;
    internal event Action? ListReadFailed;
    internal event Action<BankTransferPage, BankCountDto>? PageRead;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LaneTitle), nameof(ShowsUnmatchedLanes))]
    private BankTransferLane _lane;

    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private bool _hasLoaded;

    [ObservableProperty] private bool _canLoadNextPage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasShippingPending))]
    private int _shippingPending;

    [ObservableProperty] private string? _status;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string? _decisionNotice;

    public bool HasShippingPending => ShippingPending > 0;
    public bool ShowsUnmatchedLanes => Lane is BankTransferLane.Unmatched or BankTransferLane.Dismissed;
    public bool IsEmpty => HasLoaded && Rows.Count == 0;
    public string LaneTitle => Lane switch
    {
        BankTransferLane.Awaiting => "Onay bekleyen",
        BankTransferLane.Unmatched => "Eşleşmeyen",
        BankTransferLane.Dismissed => "Kapatılanlar",
        BankTransferLane.Approved => "Onaylananlar",
        _ => throw new ArgumentOutOfRangeException()
    };

    public Task ActivateAsync(CancellationToken ct = default)
    {
        _active = true;
        return ObserveAsync(ct);
    }

    public void Deactivate()
    {
        _active = false;
        ResetScope();
        Error = null;
        Status = null;
    }

    public Task ObserveAsync(CancellationToken ct = default)
    {
        if (!_active) return Task.CompletedTask;
        var observation = GetVerifiedObservation();
        if (observation?.Bank is not { } bank)
        {
            ResetScope();
            Error = "Banka bağlantısı doğrulanamadı.";
            return Task.CompletedTask;
        }

        var scope = new Scope(observation);
        var scopeChanged = _scope != scope;
        var enabled = bank.Enabled && !bank.Stopped;
        var laneDisabled = !enabled && Lane != BankTransferLane.Approved;
        if (scopeChanged || laneDisabled)
        {
            ResetScope();
            _scope = scope;
            Lane = enabled ? BankTransferLane.Awaiting : BankTransferLane.Approved;
        }
        else if (Enabled != enabled)
        {
            // Onaylananlar açık kalır. Önceki izinle okunan sayfa ve imleç artık kullanılamaz.
            CancelRead();
            _lastPageObservation = null;
            ClearRows();
            SelectionContextChanged?.Invoke();
        }

        Enabled = enabled;
        ShippingPending = bank.ShippingPending;
        Status = FormatStatus(bank);
        // Satış turu zaten 30 saniyede bir çalışır. Yeni gözlem, süren okumayı da geçersiz kılar.
        if (_lastPageObservation != observation)
            return ReadAsync(observation, append: false, ct);
        return Task.CompletedTask;
    }

    [RelayCommand]
    public Task SelectLaneAsync(BankTransferLane lane, CancellationToken ct = default)
    {
        if (!_active || Lane == lane || !Enum.IsDefined(lane)
            || GetCurrentObservation() is not { Bank: { } bank } observation)
            return Task.CompletedTask;
        if (Enabled != (bank.Enabled && !bank.Stopped)) return ObserveAsync(ct);
        if (!Enabled && lane != BankTransferLane.Approved) return Task.CompletedTask;

        Lane = lane;
        ClearRows();
        InvalidateSelection();
        return ReadAsync(observation, append: false, ct);
    }

    [RelayCommand]
    public Task RefreshAsync(CancellationToken ct = default)
    {
        if (!_active) return Task.CompletedTask;
        return GetCurrentLaneObservation() is { } observation
            ? ReadAsync(observation, append: false, ct)
            : ObserveAsync(ct);
    }

    [RelayCommand]
    public Task LoadNextPageAsync(CancellationToken ct = default) =>
        _active && CanLoadNextPage && GetCurrentLaneObservation() is { } observation
            ? ReadAsync(observation, append: true, ct)
            : Task.CompletedTask;

    [RelayCommand]
    private Task OpenDetailsAsync(BankTransferItem? row)
    {
        if (!_active || row is null || !_rows.Contains(row) || ShowDetailsAsync is not { } show
            || GetCurrentLaneObservation() is not { } observation)
            return Task.CompletedTask;

        var lane = Lane;
        var scope = new Scope(observation);
        var generation = _selectionGeneration;
        return show(row, observation, () => _active && Lane == lane && _scope == scope
            && _selectionGeneration == generation);
    }

    internal void OnCustomerPurged(Guid transferId, Guid customerId)
    {
        // Silinme bilgisinden önce başlayan sayfa eski öneriyi geri getirmesin.
        if (_read is not null)
        {
            CancelRead();
            _lastPageObservation = null;
            IsLoading = false;
            CanLoadNextPage = _nextCursor is not null;
        }
        if (_rows.FirstOrDefault(item => item.Id == transferId) is { } row)
            _rows[_rows.IndexOf(row)] = BankTransferDecisionViewModel.WithoutCustomer(row, customerId);
    }

    internal async Task CompleteDecisionAsync(Guid? removedId, string message, Func<Task>? refreshState = null)
    {
        if (!_active || GetCurrentObservation() is not { } previous) return;
        if (removedId is { } id && _rows.FirstOrDefault(row => row.Id == id) is { } removed)
        {
            _rows.Remove(removed);
            OnPropertyChanged(nameof(IsEmpty));
        }
        DecisionNotice = message;
        if (refreshState is not null)
        {
            // Onayın tetiklediği satış turu ile liste yenilemesi tek sayfa okumasını paylaşır.
            var generation = _selectionGeneration;
            CancelRead();
            IsLoading = false;
            await refreshState();
            if (!_active || generation != _selectionGeneration) return;
            if (GetCurrentObservation() != previous)
            {
                await ObserveAsync();
                return;
            }
        }
        await RefreshAsync();
    }

    private BankStateObservation? GetVerifiedObservation() =>
        _getObservation() is { Bank: { WpfScopeVerified: true } } observation ? observation : null;

    private BankStateObservation? GetCurrentObservation() =>
        GetVerifiedObservation() is { } observed && _scope == new Scope(observed) ? observed : null;

    private BankStateObservation? GetCurrentLaneObservation() =>
        GetCurrentObservation() is { Bank: { } bank } observed && Enabled == (bank.Enabled && !bank.Stopped)
            && (Enabled || Lane == BankTransferLane.Approved)
            ? observed : null;

    private async Task ReadAsync(BankStateObservation observation, bool append, CancellationToken ct)
    {
        var lane = Lane;
        var cursor = append ? _nextCursor : null;
        CancelRead();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _read = request;
        if (!append) _lastPageObservation = observation;
        IsLoading = true;
        CanLoadNextPage = false;
        Error = null;

        try
        {
            var result = await _readPage(observation, StateName(lane), cursor, request.Token);
            if (request.IsCancellationRequested || !ReferenceEquals(_read, request) || Lane != lane
                || GetCurrentLaneObservation() is null)
                return;

            if (result is not { Status: 200, Value: { } page })
            {
                ClearRows();
                Error = "Havale listesi okunamadı. Yenileyip tekrar deneyin.";
                ListReadFailed?.Invoke();
                return;
            }

            if (!append) ClearRows();
            foreach (var row in page.Items)
                if (_seen.Add(row.Id)) _rows.Add(Enabled ? row : PaymentFieldsOnly(row));
            _nextCursor = page.NextCursor == cursor ? null : page.NextCursor;
            HasLoaded = true;
            OnPropertyChanged(nameof(IsEmpty));
            if (Enabled && !append && observation.Bank is { } bank) PageRead?.Invoke(page, bank);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_read, request))
            {
                _read = null;
                IsLoading = false;
                CanLoadNextPage = _nextCursor is not null;
            }
        }
    }

    private void ResetScope()
    {
        CancelRead();
        _scope = null;
        _lastPageObservation = null;
        IsLoading = false;
        Enabled = false;
        ShippingPending = 0;
        Status = null;
        DecisionNotice = null;
        ClearRows();
        InvalidateSelection();
    }

    private void InvalidateSelection()
    {
        _selectionGeneration++;
        SelectionContextChanged?.Invoke();
    }

    private void CancelRead()
    {
        var previous = _read;
        _read = null;
        previous?.Cancel();
    }

    private void ClearRows()
    {
        _rows.Clear();
        _seen.Clear();
        _nextCursor = null;
        HasLoaded = false;
        CanLoadNextPage = false;
    }

    internal static BankTransferItem PaymentFieldsOnly(BankTransferItem item) => item with
    {
        IbanMasked = null, Description = null, DescriptionPurged = false,
        Proposal = null, ManualCustomer = null, Layer = null, Candidates = [], AskReasons = [],
        Requests = null, DismissReason = null
    };

    private static string StateName(BankTransferLane lane) => lane switch
    {
        BankTransferLane.Awaiting => "awaiting",
        BankTransferLane.Unmatched => "unmatched",
        BankTransferLane.Dismissed => "dismissed",
        BankTransferLane.Approved => "approved",
        _ => throw new ArgumentOutOfRangeException(nameof(lane))
    };

    private static string? FormatStatus(BankCountDto bank)
    {
        if (bank.Stopped) return "Banka bağlantısı durduruldu.";
        if (!bank.Enabled) return "Havale soruları kapalı.";
        return !bank.FeedStale ? null : bank.LastBankDataAt is { } last
            ? $"Banka verisi {last.ToLocalTime():g} tarihinden beri gelmiyor."
            : "Banka verisi henüz gelmedi.";
    }
}
