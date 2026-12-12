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
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
    private readonly Func<BankStateObservation?> _getObservation;
    private readonly Func<BankStateObservation, string, string?, CancellationToken,
        Task<BankApiResult<BankTransferPage>>> _readPage;
    private readonly TimeProvider _time;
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
    private long? _lastStarted;
    private string? _nextCursor;

    public BankTransfersViewModel(Func<BankStateObservation?> getObservation,
        Func<BankStateObservation, string, string?, CancellationToken, Task<BankApiResult<BankTransferPage>>> readPage,
        TimeProvider? time = null)
    {
        _getObservation = getObservation;
        _readPage = readPage;
        _time = time ?? TimeProvider.System;
        Rows = new ReadOnlyObservableCollection<BankTransferItem>(_rows);
    }

    public ReadOnlyObservableCollection<BankTransferItem> Rows { get; }
    public BankShippingStepsViewModel? ShippingSteps { get; internal set; }
    internal Func<BankTransferItem, BankStateObservation, Func<bool>, Task>? ShowDetailsAsync { get; set; }
    internal event Action? SelectionContextChanged;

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
        var laneDisabled = !bank.Enabled && Lane != BankTransferLane.Approved;
        if (scopeChanged || laneDisabled)
        {
            ResetScope();
            _scope = scope;
            Lane = bank.Enabled ? BankTransferLane.Awaiting : BankTransferLane.Approved;
        }

        Enabled = bank.Enabled;
        ShippingPending = bank.ShippingPending;
        Status = FormatStatus(bank);
        if (scopeChanged || laneDisabled
            || (!IsLoading && (_lastStarted is null || _time.GetElapsedTime(_lastStarted.Value) >= RefreshInterval)))
            return ReadAsync(observation, append: false, ct);
        return Task.CompletedTask;
    }

    [RelayCommand]
    public Task SelectLaneAsync(BankTransferLane lane, CancellationToken ct = default)
    {
        if (!_active || Lane == lane || !Enum.IsDefined(lane)
            || GetCurrentObservation() is not { Bank: { } bank } observation
            || (!bank.Enabled && lane != BankTransferLane.Approved))
            return Task.CompletedTask;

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

    internal Task CompleteDecisionAsync(Guid? removedId, string message)
    {
        if (!_active || GetCurrentObservation() is null) return Task.CompletedTask;
        if (removedId is { } id && _rows.FirstOrDefault(row => row.Id == id) is { } removed)
        {
            _rows.Remove(removed);
            OnPropertyChanged(nameof(IsEmpty));
        }
        DecisionNotice = message;
        return RefreshAsync();
    }

    private BankStateObservation? GetVerifiedObservation() =>
        _getObservation() is { Bank: { WpfScopeVerified: true } } observation ? observation : null;

    private BankStateObservation? GetCurrentObservation() =>
        GetVerifiedObservation() is { } observed && _scope == new Scope(observed) ? observed : null;

    private BankStateObservation? GetCurrentLaneObservation() =>
        GetCurrentObservation() is { Bank: { } bank } observed && (bank.Enabled || Lane == BankTransferLane.Approved)
            ? observed : null;

    private async Task ReadAsync(BankStateObservation observation, bool append, CancellationToken ct)
    {
        var lane = Lane;
        var cursor = append ? _nextCursor : null;
        CancelRead();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _read = request;
        if (!append) _lastStarted = _time.GetTimestamp();
        IsLoading = true;
        CanLoadNextPage = false;
        Error = null;

        try
        {
            var result = await _readPage(observation, StateName(lane), cursor, request.Token);
            if (request.IsCancellationRequested || !ReferenceEquals(_read, request) || Lane != lane
                || GetCurrentObservation() is not { Bank: { } bank }
                || (!bank.Enabled && lane != BankTransferLane.Approved))
                return;

            if (result is not { Status: 200, Value: { } page })
            {
                ClearRows();
                Error = "Havale listesi okunamadı. Yenileyip tekrar deneyin.";
                return;
            }

            if (!append) ClearRows();
            foreach (var row in page.Items)
                if (_seen.Add(row.Id)) _rows.Add(row);
            _nextCursor = page.NextCursor == cursor ? null : page.NextCursor;
            HasLoaded = true;
            OnPropertyChanged(nameof(IsEmpty));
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
        _lastStarted = null;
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
