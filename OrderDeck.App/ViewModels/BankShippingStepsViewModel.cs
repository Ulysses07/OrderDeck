using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OrderDeck.App.Formatting;
using OrderDeck.App.Services.Sync;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

/// <summary>Havaleler sekmesi açıkken görülen kargo adımları. Sayaç satış kalp atışından gelir.</summary>
public sealed partial class BankShippingStepsViewModel(
    Func<BankStateObservation?> getObservation,
    Func<BankStateObservation, CancellationToken, Task<BankApiResult<ShippingStepListDto>>> load) : ObservableObject
{
    private const int ServerLimit = 200;
    private BankStateObservation? _openedScope;
    private CancellationTokenSource? _read;
    private DateTimeOffset? _readAt;
    private long _uiGeneration;
    private bool _active;
    private readonly HashSet<Guid> _unmarkedSteps = [];

    internal Func<ShippingStepItemDto, BankStateObservation, Func<bool>, Task>? ShowStepAsync { get; set; }
    internal event Action? DecisionUiInvalidated;
    internal bool IsDecisionActive { get; private set; }
    internal bool NeedsFreshSelection(Guid stepId) => _unmarkedSteps.Contains(stepId);
    internal void MarkSelectionStale(Guid stepId) => _unmarkedSteps.Add(stepId);

    // Doğrulama okumasını bir satış turu iptal etse de kartı ancak yeni liste geri getirebilir.
    internal void InvalidateUnconfirmedStep(Guid stepId) =>
        Rows = Rows.Where(row => row.Step.Id != stepId).ToArray();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCard), nameof(IsTruncated))]
    private int _pendingCount;

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private IReadOnlyList<Row> _rows = [];

    public bool HasCard => PendingCount > 0;
    public bool IsTruncated => PendingCount > ServerLimit;

    public Task ActivateAsync()
    {
        _active = true;
        return ObserveAsync();
    }

    public void Deactivate()
    {
        if (!_active) return;
        _active = false;
        ResetUi();
    }

    private Task ObserveAsync()
    {
        if (!_active) return Task.CompletedTask;
        var observation = getObservation();
        if (observation?.Bank is not { WpfScopeVerified: true } bank)
        {
            if (_openedScope is not null) ResetScope(null);
            return Task.CompletedTask;
        }

        if (!IsSameScope(_openedScope, observation)) ResetScope(observation);
        var previousCount = PendingCount;
        PendingCount = bank.ShippingPending;
        if (PendingCount <= 0)
        {
            if (previousCount > 0) InvalidateDecisionUi();
            ClearRead();
            _readAt = null;
            return Task.CompletedTask;
        }

        if (observation.IsStale)
        {
            CancelRead();
            IsLoading = false;
            _readAt = null;
            return Task.CompletedTask;
        }
        return _readAt == observation.ObservedAt && previousCount == PendingCount
            ? Task.CompletedTask : ReadAsync(observation);
    }

    [RelayCommand]
    public Task RefreshAsync()
    {
        if (CurrentScope() is not { IsStale: false, Bank: { ShippingPending: > 0 } } current) return Task.CompletedTask;
        return ReadAsync(current);
    }

    [RelayCommand]
    private async Task OpenStepAsync(Row? row)
    {
        if (IsDecisionActive || row is null || !row.CanDecide || !Rows.Contains(row) || ShowStepAsync is not { } open
            || CurrentScope() is not { IsStale: false, Bank: { ShippingPending: > 0 } } current)
            return;

        var generation = _uiGeneration;
        IsDecisionActive = true;
        try
        {
            await open(row.Step, current, () => generation == _uiGeneration
                && CurrentScope() is { Bank: { ShippingPending: > 0 } });
        }
        finally { IsDecisionActive = false; }
    }

    private BankStateObservation? CurrentScope()
    {
        if (!_active) return null;
        var now = getObservation();
        return IsScopeCurrent(_openedScope, now) ? now : null;
    }

    internal bool IsUiCurrent(BankStateObservation scope) => IsSameScope(scope, CurrentScope());

    internal static bool IsScopeCurrent(BankStateObservation? expected, BankStateObservation? current) =>
        current?.Bank is { WpfScopeVerified: true } && IsSameScope(expected, current);

    internal static bool IsSameScope(BankStateObservation? expected, BankStateObservation? current) =>
        expected?.HasSameScope(current) == true;

    private async Task ReadAsync(BankStateObservation observation)
    {
        CancelRead();
        using var read = new CancellationTokenSource();
        _read = read;
        _readAt = observation.ObservedAt;
        IsLoading = true;
        Error = null;
        try
        {
            var result = await load(observation, read.Token);
            if (!ReferenceEquals(_read, read) || CurrentScope() is not { IsStale: false, Bank: { ShippingPending: > 0 } }) return;
            if (result is not { Status: 200, Value: { } page })
            {
                Rows = [];
                Error = "Kargo adımları okunamadı. Listeyi yenileyin.";
                return;
            }
            Rows = page.Items.Select(step => new Row(step)).ToArray();
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_read, read))
            {
                _read = null;
                IsLoading = false;
            }
        }
    }

    private void ResetScope(BankStateObservation? observation)
    {
        _openedScope = observation;
        _unmarkedSteps.Clear();
        ResetUi();
    }

    private void ResetUi()
    {
        InvalidateDecisionUi();
        ClearRead();
        _readAt = null;
        PendingCount = 0;
        Notice = null;
    }

    private void InvalidateDecisionUi()
    {
        _uiGeneration++;
        DecisionUiInvalidated?.Invoke();
    }

    private void ClearRead()
    {
        CancelRead();
        IsLoading = false;
        Error = null;
        Rows = [];
    }

    private void CancelRead()
    {
        var pending = _read;
        _read = null;
        pending?.Cancel();
    }

    public sealed record Row(ShippingStepItemDto Step)
    {
        public string CustomerDisplay
        {
            get
            {
                // Sunucunun gösterim alanı (handle); eski sunucunun yolladığı YouTube kanal kimliği basılmaz.
                var username = CustomerIdentityText.ServerHandle(Step.Customer.Platform, Step.Customer.Username);
                var platform = Step.Customer.Platform;
                if (string.IsNullOrWhiteSpace(username)) username = "Müşteri adı yok";
                return string.IsNullOrWhiteSpace(platform) ? username : $"{username} · {platform}";
            }
        }

        public bool CanDecide => Step.State is "needsdecision" or "boundneedsdecision"
            && Step.Reason is not ("modeoff" or "retryexhausted")
            && Step.AllowedDecisions.Count > 0;

        public bool ShowLiveNotice => CanDecide && Step.Live;

        public string Reason => Step.Reason switch
        {
            "shortage" => "Ödeme eksik",
            "recipientpays" => "Alıcı ödemeli kargo",
            "ordersetunknown" => "Ödenen siparişler seçilmeli",
            "orderschanged" => "Siparişler değişti",
            "nothingtobind" => "Bağlanacak sipariş seçilmeli",
            "threshold" => "Ücretsiz kargo eşiği",
            "modeoff" => "Satış senkronu kapalı. Elle gir sekmesini kullanın.",
            "retryexhausted" => "Kargo bağlantısı yeniden denenemedi",
            "sessionlive" => "Yayın devri bekleniyor",
            _ => Step.State == "reverting" ? "Kargo bağlantısı geri alınıyor" : "Kargo adımı bekliyor"
        };
    }
}
