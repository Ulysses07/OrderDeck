using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using OrderDeck.App.Services.Sync;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

/// <summary>Açık havalenin geri alma eylemleri. Komutlar ve yaşam döngüsü UI iş parçacığından çağrılır.</summary>
public sealed class BankTransferRevertViewModel : ViewModelBase, IDisposable
{
    private const string Uncertain = "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.";
    private const string BankRevertHint = "Bu tahsisi geri almak için ilgili havalenin “Geri al” eylemini kullanın.";
    private const string AllocationRefreshNotice =
        "Tahsis bilgileri yenilenirken geri alma isteği gönderilmedi. Tahsis hâlâ listedeyse bilgileri kontrol edip yeniden onaylayın.";
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");
    private static readonly IReadOnlyList<RevertReason> ReasonChoices = Array.AsReadOnly(new RevertReason[]
    {
        new("wrong-customer", "Yanlış müşteri"),
        new("not-customer-payment", "Müşteri ödemesi değil"),
        new("bank-returned", "Banka iade etti"),
        new("data-subject-objection", "İlgili kişi itirazı"),
        new("other", "Diğer")
    });

    private readonly BankStateObservation _scope;
    private readonly BankTransferDecisionViewModel _detail;
    private readonly Func<BankStateObservation, Guid, BankRevertRequest, CancellationToken,
        Task<BankApiResult<BankRevertResultDto>>> _revert;
    private readonly Func<BankStateObservation, Guid, AllocationReverseRequest, CancellationToken,
        Task<BankApiResult<AllocationReverseResultDto>>> _reverseAllocation;
    private readonly Func<Guid?, string, Task> _completionRefresh;
    private readonly HashSet<Guid> _bankAllocationIds = [];
    private CancellationTokenSource? _flight;
    private BankAllocationRowDto? _inFlightAllocation;
    private bool _needsNewSelection;
    private bool _disposed;
    private string? _selectedReasonCode;
    private string? _resultMessage;
    private BankRevertResultDto? _revertResult;

    public BankTransferRevertViewModel(LicenseApiClient api, BankStateObservation scope,
        BankTransferDecisionViewModel detail, Func<Guid?, string, Task> completionRefresh)
        : this(scope, detail,
            (observed, id, request, ct) => api.RevertBankTransferAsync(observed.LicenseId, id, request, observed.AuthGeneration, ct, detail.CanRetryPost),
            (observed, id, request, ct) => api.ReverseBankAllocationAsync(observed.LicenseId, id, request, observed.AuthGeneration, ct, detail.CanRetryPost),
            completionRefresh)
    {
    }

    internal BankTransferRevertViewModel(BankStateObservation scope, BankTransferDecisionViewModel detail,
        Func<BankStateObservation, Guid, BankRevertRequest, CancellationToken, Task<BankApiResult<BankRevertResultDto>>> revert,
        Func<BankStateObservation, Guid, AllocationReverseRequest, CancellationToken,
            Task<BankApiResult<AllocationReverseResultDto>>> reverseAllocation,
        Func<Guid?, string, Task> completionRefresh)
    {
        _scope = scope;
        _detail = detail;
        _revert = revert;
        _reverseAllocation = reverseAllocation;
        _completionRefresh = completionRefresh;
        _detail.PropertyChanged += OnDetailChanged;
    }

    private BankTransferItem Row => _detail.OpenedItem;
    private bool IsReceiptLink => Row.Decision == "closedbyreceipt";
    public bool IsApproved => Row.Decision is "approved" or "autoapproved" or "closedbyreceipt";
    public bool IsCurrent => !_disposed && _detail.IsCurrent && _scope.LicenseId == _detail.LicenseId
        && _scope.Bank is { WpfScopeVerified: true };
    public bool IsBusy => _flight is not null;
    internal bool NeedsShippingRefresh { get; private set; }
    public bool CanInteract => IsCurrent && _detail.CanWrite && _detail.DecisionBlockReason is null
        && Row.Id != Guid.Empty && !IsBusy && !_needsNewSelection
        && (IsApproved || (_detail.CanReadDetails && !_detail.IsReadingRequests));
    public bool CanRevert => IsApproved && CanInteract && (Row.TransactionDeleted || Row.DecisionRevision is >= 0)
        && SelectedReasonCode is not null;

    public string Header => IsApproved ? "Onaylanan havale" : "Havale ayrıntısı";
    public string RevertLabel => IsReceiptLink ? "Bağı kaldır" : "Geri al";
    public string? ApprovalStatus => RevertResult is not null
        ? (IsReceiptLink ? "Dekont bağı kaldırıldı" : "Onay geri alındı")
        : Row.Decision switch
        {
            "approved" => "Onaylandı",
            "autoapproved" => "Otomatik onaylandı",
            "closedbyreceipt" => "Dekontla eşleştirildi",
            _ => null
        };
    public string? ApprovalSourceLabel => FormatApprovalSource(Row.ApprovalSource);
    public string? ApprovedByLabel => FormatApprovedBy(Row.ApprovedBy);
    internal static string? FormatApprovalSource(string? source) => source switch
    {
        "bankhuman" => "Banka onayı",
        "bankauto" => "Otomatik banka onayı",
        "receipthuman" => "Dekont onayı",
        _ => null
    };
    internal static string? FormatApprovedBy(string? role) => role switch
    {
        "owner" => "Hesap sahibi",
        "staff" => "Personel",
        "system" => "Sistem",
        _ => null
    };
    public DateTime? ApprovedAtLocal => Row.DecidedAt?.LocalDateTime;
    public string? ShipmentStatus => FormatShipmentStatus(Row);

    internal static string? FormatShipmentStatus(BankTransferItem row) => (row.ShipmentState, row.ShipmentReason) switch
    {
        ("waiting", "sessionlive") => "Yayın devredilince bağlanacak",
        ("waiting", "modeoff") => "Satış senkronu kapalı",
        ("waiting", "retryexhausted") => "Kargo bağlantısı yeniden denenecek",
        ("waiting", _) => "Kargo bağlantısı bekliyor",
        ("needsdecision" or "boundneedsdecision", _) => "Kargo kararı bekliyor",
        ("bound", _) => "Kargo adımı tamamlandı",
        ("reverting", _) => "Kargo adımının geri alınması bekleniyor",
        ("closed", _) => "Kargo adımı kapandı",
        _ => null
    };
    public string? ShipmentDifferenceText => FormatShipmentDifference(Row);
    internal static string? FormatShipmentDifference(BankTransferItem row) => row.ShipmentDifference is { } difference
        ? $"{difference.ToString("N2", Turkish)} ₺ fark, bakiyeye yazılmadı" : null;

    public sealed record RevertReason(string Code, string Label);
    public IReadOnlyList<RevertReason> Reasons => ReasonChoices;
    public string? SelectedReasonCode
    {
        get => _selectedReasonCode;
        set
        {
            if (IsApproved && CanInteract && (value is null || Reasons.Any(reason => reason.Code == value))
                && SetProperty(ref _selectedReasonCode, value))
                OnPropertyChanged(nameof(CanRevert));
        }
    }

    public IReadOnlyList<BankAllocationRowDto> Allocations
    {
        get
        {
            if (!IsCurrent) return [];
            var provided = IsApproved ? Row.Requests?.Allocations : _detail.CanReadDetails ? _detail.VerifiedAllocations : null;
            return provided?.Where(row => row is { Kind: "payment" or "bank" } && row.Id != Guid.Empty)
                .DistinctBy(row => row.Id).ToArray() ?? [];
        }
    }
    public bool HasAllocations => Allocations.Count > 0;
    public string ReverseAllocationLabel => "Tahsisi geri al";

    public sealed record AllocationEntry(BankAllocationRowDto Row, string Display)
    {
        public string ActionName => $"Tahsisi geri al · {Display}";
    }

    public IEnumerable<AllocationEntry> AllocationEntries => Allocations.Select(row =>
    {
        // Eski sunucu kapsam ve tarihi yalnız listede kalan istek için verir.
        var listed = row.RequestedAt is null || row.ScopeKey is null
            ? _detail.Requests.FirstOrDefault(choice => choice.Row.RecordId == row.RecordId)?.Row : null;
        var scope = row.ScopeKey ?? listed?.ScopeKey;
        var requested = row.RequestedAt ?? listed?.RequestedAt;
        var parts = new List<string> { $"{row.Amount.ToString("N2", Turkish)} ₺" };
        if (scope is not null) parts.Add(scope);
        if (requested is { } at) parts.Add(at.LocalDateTime.ToString("g", Turkish));
        parts.Add($"İstek kodu · {row.RecordId:N}");
        parts.Add($"Tahsis kodu · {row.Id:N}");
        return new AllocationEntry(row, string.Join(" · ", parts));
    });

    public BankRevertResultDto? RevertResult => _revertResult;
    public Guid? RecipientPaysCustomerId => IsCurrent && RevertResult is { RecipientPaysFlagSet: true }
        ? _detail.PaymentCustomer?.Id : null;
    public string? ResultMessage
    {
        get => _resultMessage;
        private set => SetProperty(ref _resultMessage, value);
    }

    public bool CanReverseAllocation(BankAllocationRowDto? row) => CanInteract
        && FindAllocation(row) is { Kind: "payment" } allocation && !RequiresBankRevert(allocation);

    internal void ReportAllocationRefresh() => ResultMessage = AllocationRefreshNotice;

    public string? GetAllocationHint(BankAllocationRowDto? row) =>
        FindAllocation(row) is { } allocation && RequiresBankRevert(allocation) ? BankRevertHint : null;

    public Task RevertAsync()
    {
        if (!CanRevert) return Task.CompletedTask;

        var id = Row.Id;
        var request = new BankRevertRequest(SelectedReasonCode, Row.TransactionDeleted ? null : Row.DecisionRevision, Guid.NewGuid());
        return SendAsync(ct => _revert(_scope, id, request, ct), CompleteRevert);
    }

    /// <summary>Çağıran görünüm tahsis için ayrı onayı aldıktan sonra çağırır.</summary>
    public Task ReverseAllocationAsync(BankAllocationRowDto? row)
    {
        if (!CanInteract || FindAllocation(row) is not { } allocation) return Task.CompletedTask;
        if (RequiresBankRevert(allocation))
        {
            ResultMessage = BankRevertHint;
            return Task.CompletedTask;
        }

        var id = allocation.Id;
        var request = new AllocationReverseRequest(Guid.NewGuid());
        if (ResultMessage == AllocationRefreshNotice) ResultMessage = null;
        return SendAsync(ct => _reverseAllocation(_scope, id, request, ct), result => CompleteAllocation(id, result), allocation);
    }

    /// <summary>Çekmecenin seçimi ya da canlı banka kapsamı değiştiğinde çağırır.</summary>
    public void RefreshContext()
    {
        if (!IsCurrent)
        {
            Dispose();
            return;
        }

        CancelUnavailableAllocation();
        NotifyAllocations();
        NotifyAvailability();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _detail.PropertyChanged -= OnDetailChanged;
        var flight = _flight;
        _flight = null;
        _inFlightAllocation = null;
        if (flight is not null && _detail.IsPostOwnerCurrent?.Invoke() != true) flight.Cancel();
        OnPropertyChanged(nameof(IsCurrent));
        OnPropertyChanged(nameof(RecipientPaysCustomerId));
        NotifyAllocations();
        NotifyAvailability();
    }

    private async Task SendAsync<T>(Func<CancellationToken, Task<BankApiResult<T>>> send,
        Func<BankApiResult<T>, Completion> complete, BankAllocationRowDto? allocation = null) where T : class
    {
        using var flight = new CancellationTokenSource();
        _flight = flight;
        _inFlightAllocation = allocation;
        var registered = false;
        try
        {
            NotifyAvailability();
            if (_detail.DecisionBlockReason is not null || !IsActionCurrent() || !_detail.TryBeginPost()) return;
            registered = true;

            BankApiResult<T> result;
            try
            {
                result = await send(flight.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                result = new(null, 0, "network");
            }

            if (flight.IsCancellationRequested || !(_detail.IsPostOwnerCurrent?.Invoke() ?? IsActionCurrent()))
                return;
            if (result.Code == "account-changed")
            {
                Dispose();
                return;
            }

            var completion = complete(result);
            // Yanıt kaybolsa da ödeme veya tahsis geri alınmış ve başka bir adım açılmış olabilir.
            // Dekont bağını kaldırmak kargo adımlarını değiştirmez.
            NeedsShippingRefresh = (allocation is not null || !IsReceiptLink)
                && (result.Status is (>= 200 and < 300) or 408 or >= 500
                    || result is { Status: 0, Code: "network" or null });
            if (IsActionCurrent())
            {
                if (completion.BankAllocationId is { } bankAllocationId)
                    _bankAllocationIds.Add(bankAllocationId);
                else
                    _needsNewSelection = true;

                if (completion.Reverted is { } reverted)
                {
                    _revertResult = reverted;
                    OnPropertyChanged(nameof(RevertResult));
                    OnPropertyChanged(nameof(ApprovalStatus));
                    OnPropertyChanged(nameof(RecipientPaysCustomerId));
                }

                if (IsActionCurrent()) ResultMessage = completion.Message;
            }
            if (IsActionCurrent() || _detail.IsPostOwnerCurrent?.Invoke() == true)
                await _completionRefresh(completion.RemovedId, completion.Message);
        }
        catch (OperationCanceledException) when (!IsActionCurrent()) { }
        finally
        {
            if (registered) _detail.EndPost();
            if (!IsCurrent) Dispose();
            if (ReferenceEquals(_flight, flight))
            {
                _flight = null;
                _inFlightAllocation = null;
                NotifyAvailability();
                NotifyAllocations();
            }
        }

        bool IsActionCurrent() => IsCurrent && !flight.IsCancellationRequested
            && (allocation is null || FindAllocation(allocation) is not null);
    }

    private Completion CompleteRevert(BankApiResult<BankRevertResultDto> result)
    {
        if (result is not { Status: 200, Value: { } value } || !IsValidRevertResult(value))
            return new(null, FailureMessage(result.Status, result.Code));

        var parts = new List<string> { IsReceiptLink ? "Dekont bağı kaldırıldı." : "Havale onayı geri alındı." };
        if (value.ShipmentDecisionKept) parts.Add("Kargo kararı duruyor");
        if (value.Shipped) parts.Add("Kargoya verilmiş");
        if (value.RecipientPaysFlagSet) parts.Add("Alıcı ödemeli işaretini müşteri kartından kaldırın.");
        return new(Row.Id, string.Join(" · ", parts), value);
    }

    private static bool IsValidRevertResult(BankRevertResultDto result) =>
        (result.PaymentStatus is "approved" or "pending" or "rejected")
        && (result is { Decision: null, DecisionRevision: null } or { Decision: "unmatched", DecisionRevision: >= 0 });

    private static Completion CompleteAllocation(Guid id, BankApiResult<AllocationReverseResultDto> result)
    {
        if (result is { Status: 409, Code: "use-bank-revert" }) return new(null, BankRevertHint, BankAllocationId: id);
        if (result is { Status: 200, Value: { } value } && value.AllocationId == id && value.ReversedAt != default)
            return new(null, "Tahsis geri alındı.");
        return new(null, FailureMessage(result.Status, result.Code));
    }

    private sealed record Completion(Guid? RemovedId, string Message, BankRevertResultDto? Reverted = null,
        Guid? BankAllocationId = null);

    private BankAllocationRowDto? FindAllocation(BankAllocationRowDto? row) =>
        row is null ? null : Allocations.FirstOrDefault(provided => provided == row);

    private bool RequiresBankRevert(BankAllocationRowDto row) => row.Kind == "bank" || _bankAllocationIds.Contains(row.Id);

    private void OnDetailChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(BankTransferDecisionViewModel.IsCurrent)
            or nameof(BankTransferDecisionViewModel.DecisionBlockReason)
            or nameof(BankTransferDecisionViewModel.Allocations)) RefreshContext();
        else if (args.PropertyName == nameof(BankTransferDecisionViewModel.IsReadingRequests))
            OnPropertyChanged(nameof(CanInteract));
    }

    private void CancelUnavailableAllocation()
    {
        if (_inFlightAllocation is { } row && FindAllocation(row) is null) _flight?.Cancel();
    }

    private void NotifyAvailability()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanInteract));
        OnPropertyChanged(nameof(CanRevert));
    }

    private void NotifyAllocations()
    {
        OnPropertyChanged(nameof(Allocations));
        OnPropertyChanged(nameof(AllocationEntries));
        OnPropertyChanged(nameof(HasAllocations));
    }

    private static string FailureMessage(int status, string? code) => code switch
    {
        "already-decided" => "Başka yerde yanıtlandı",
        "stale" => "Bilgi değişti, yenilendi",
        "revert-window" => "Bu onayı hesap sahibi geri alabilir",
        "owner-only" => "Tahsisi yalnız hesap sahibi geri alabilir.",
        "submission-blocked" => "Geri alma isteği gönderilmedi. Bağlantıyı ve güncel listeyi kontrol edin.",
        "account-unavailable" or "invalid-license" => "Banka bağlantısı doğrulanamadı.",
        "bank-client-unavailable" => "Banka bağlantısı kullanılamıyor.",
        _ => status switch
        {
            0 or 408 or >= 500 or (>= 200 and < 300) => Uncertain,
            400 => "Geri alma isteği geçersiz. Listeyi yenileyin.",
            401 => "Oturum doğrulanamadı. Yeniden giriş yapın.",
            403 => "Geri alma işlemi için yetkiniz yok.",
            404 => "Geri alınacak kayıt bulunamadı.",
            409 => "Bilgi değişti. Listeyi yenileyin.",
            _ => "Geri alma işlemi tamamlanamadı. Listeyi yenileyin."
        }
    };
}
