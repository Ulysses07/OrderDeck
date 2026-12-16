using System.ComponentModel;
using System.IO;
using System.Net.Http;
using OrderDeck.App.Services.Sync;
using OrderDeck.Licensing.Api;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

/// <summary>Açık havale ayrıntısındaki tek karar gönderimi. Komutlar ve yaşam döngüsü UI iş parçacığından çağrılır.</summary>
public sealed class BankTransferDecisionActions : ViewModelBase, IDisposable
{
    public const int MaxDismissNoteLength = 300;
    private const string Uncertain = "İşlemin sonucu doğrulanamadı. Listeyi yenileyin.";

    internal enum Operation { Confirm, Decline, Dismiss, Restore }

    private readonly BankTransferDecisionViewModel _detail;
    private readonly Func<bool> _canWriteCurrent;
    private readonly Func<Operation, Guid, object, CancellationToken, Task<BankApiResult<BankDecisionResultDto>>> _write;
    private readonly Func<Guid?, string, Task> _completionRefresh;
    private CancellationTokenSource? _flight;
    private bool _accepted;
    private bool _disposed;
    private string? _resultMessage;
    private string? _dismissReason;
    private string _dismissNote = "";

    public BankTransferDecisionActions(LicenseApiClient api, BankStateObservation scope,
        BankTransferDecisionViewModel detail, Func<bool> canWriteCurrent, Func<Guid?, string, Task> completionRefresh)
        : this(detail, () => scope.LicenseId == detail.LicenseId
            && scope.Bank is { WpfScopeVerified: true, Enabled: true, Stopped: false } && canWriteCurrent(),
            (operation, id, request, ct) => operation switch
            {
                Operation.Confirm => api.ConfirmBankTransferAsync(scope.LicenseId, id, (BankConfirmRequest)request, scope.AuthGeneration, ct, detail.CanRetryPost),
                Operation.Decline => api.DeclineBankTransferAsync(scope.LicenseId, id, (BankDecisionRequest)request, scope.AuthGeneration, ct, detail.CanRetryPost),
                Operation.Dismiss => api.DismissBankTransferAsync(scope.LicenseId, id, (BankDismissRequest)request, scope.AuthGeneration, ct, detail.CanRetryPost),
                Operation.Restore => api.RestoreBankTransferAsync(scope.LicenseId, id, (BankDecisionRequest)request, scope.AuthGeneration, ct, detail.CanRetryPost),
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            }, completionRefresh)
    {
    }

    internal BankTransferDecisionActions(BankTransferDecisionViewModel detail, Func<bool> canWriteCurrent,
        Func<Operation, Guid, object, CancellationToken, Task<BankApiResult<BankDecisionResultDto>>> write,
        Func<Guid?, string, Task> completionRefresh)
    {
        _detail = detail;
        _canWriteCurrent = canWriteCurrent;
        _write = write;
        _completionRefresh = completionRefresh;
        _detail.PropertyChanged += OnDetailChanged;
    }

    public bool CanReview => HasDecisionRow && _detail.OpenedItem.Decision is "awaiting" or "unmatched";
    public bool CanRestore => HasDecisionRow && _detail.OpenedItem.Decision == "dismissed";
    public bool CanInteract => !_accepted && _detail.DecisionBlockReason is null
        && (CanReview || CanRestore) && !_disposed && _detail.CanWrite && _canWriteCurrent();
    public bool CanConfirm => CanInteract && CanReview && _detail.CanConfirm;
    public bool CanDecline => CanInteract && _detail.OpenedItem.Decision == "awaiting";
    public bool CanDismiss => CanInteract && CanReview
        && DismissReason is "own-transfer" or "marketplace-payout" or "refund" or "other"
        && DismissNote.Length <= MaxDismissNoteLength
        && (DismissReason == "other" || string.IsNullOrWhiteSpace(DismissNote));
    public bool CanEnterDismissNote => CanInteract && CanReview && DismissReason == "other";
    public bool IsBusy => _flight is not null;
    internal bool ApprovalApplied { get; private set; }
    public string? ResultMessage
    {
        get => _resultMessage;
        private set => SetProperty(ref _resultMessage, value);
    }

    public string? DismissReason
    {
        get => _dismissReason;
        set
        {
            if (!CanInteract || !CanReview || !SetProperty(ref _dismissReason, value)) return;
            if (value != "other") DismissNote = "";
            OnPropertyChanged(nameof(CanDismiss));
            OnPropertyChanged(nameof(CanEnterDismissNote));
        }
    }

    public string DismissNote
    {
        get => _dismissNote;
        set
        {
            if (CanInteract && CanReview && SetProperty(ref _dismissNote, value ?? ""))
                OnPropertyChanged(nameof(CanDismiss));
        }
    }

    private bool HasDecisionRow => _detail.OpenedItem is { TransactionDeleted: false, DecisionRevision: >= 0 } row
        && row.Id != Guid.Empty;
    private bool IsCurrent => !_disposed && _detail.IsCurrent;

    public Task ConfirmAsync() => CanConfirm ? SendAsync(Operation.Confirm) : Task.CompletedTask;
    public Task DeclineAsync() => CanDecline ? SendAsync(Operation.Decline) : Task.CompletedTask;
    public Task DismissAsync() => CanDismiss ? SendAsync(Operation.Dismiss) : Task.CompletedTask;
    public Task RestoreAsync() => CanInteract && CanRestore ? SendAsync(Operation.Restore) : Task.CompletedTask;

    /// <summary>Yazma iznini etkileyen gözlem değiştiğinde çağrılır.</summary>
    public void RefreshContext()
    {
        if (_disposed) return;
        if (!_detail.IsCurrent) Dispose();
        else NotifyAvailability();
    }

    internal void RequireNewSelection()
    {
        _accepted = true;
        NotifyAvailability();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _detail.PropertyChanged -= OnDetailChanged;
        var flight = _flight;
        _flight = null;
        if (flight is not null && _detail.IsPostOwnerCurrent?.Invoke() != true) flight.Cancel();
        if (flight is not null) OnPropertyChanged(nameof(IsBusy));
        NotifyAvailability();
    }

    private async Task SendAsync(Operation operation)
    {
        if (BuildRequest(operation) is not { } request) return;
        var id = _detail.OpenedItem.Id;
        using var flight = new CancellationTokenSource();
        _accepted = true;
        _flight = flight;
        var registered = false;

        try
        {
            OnPropertyChanged(nameof(IsBusy));
            NotifyAvailability();
            if (_disposed || _detail.DecisionBlockReason is not null || !_canWriteCurrent() || !_detail.TryBeginPost())
            {
                _accepted = false;
                NotifyAvailability();
                return;
            }

            registered = true;
            BankApiResult<BankDecisionResultDto> result;
            try
            {
                result = await _write(operation, id, request, flight.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                result = new(null, 0, "network");
            }

            if (flight.IsCancellationRequested || result.Code == "account-changed"
                || !(_detail.IsPostOwnerCurrent?.Invoke() ?? IsCurrent)) return;
            var success = result is { Status: 200, Value: { DecisionRevision: >= 0 } value }
                && !string.IsNullOrWhiteSpace(value.Decision);
            ApprovalApplied = success && operation == Operation.Confirm && result.Value!.Decision == "approved";
            var message = success ? SuccessMessage(operation, result.Value!) : FailureMessage(result);
            if (IsCurrent) ResultMessage = message;
            await _completionRefresh(success ? id : null, message);
        }
        catch (OperationCanceledException) when (!IsCurrent) { }
        finally
        {
            if (registered) _detail.EndPost();
            if (ReferenceEquals(_flight, flight))
            {
                _flight = null;
                OnPropertyChanged(nameof(IsBusy));
            }
        }
    }

    private object? BuildRequest(Operation operation)
    {
        var requestId = Guid.NewGuid();
        var revision = _detail.OpenedItem.DecisionRevision;
        return operation switch
        {
            Operation.Confirm => _detail.TryBuildConfirm(requestId, out var intent) ? intent?.Request : null,
            Operation.Dismiss => new BankDismissRequest(DismissReason,
                string.IsNullOrWhiteSpace(DismissNote) ? null : DismissNote.Trim(), revision, requestId),
            _ => new BankDecisionRequest(revision, requestId)
        };
    }

    private void OnDetailChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(BankTransferDecisionViewModel.IsCurrent)
            or nameof(BankTransferDecisionViewModel.DecisionBlockReason)) RefreshContext();
        else if (args.PropertyName == nameof(BankTransferDecisionViewModel.CanConfirm)) OnPropertyChanged(nameof(CanConfirm));
    }

    private void NotifyAvailability()
    {
        OnPropertyChanged(nameof(CanInteract));
        OnPropertyChanged(nameof(CanConfirm));
        OnPropertyChanged(nameof(CanDecline));
        OnPropertyChanged(nameof(CanDismiss));
        OnPropertyChanged(nameof(CanEnterDismissNote));
    }

    private static string SuccessMessage(Operation operation, BankDecisionResultDto result) => operation switch
    {
        Operation.Confirm when result.Decision == "closedbyreceipt" => "Havale dekontla eşleştirildi.",
        Operation.Confirm => "Havale onaylandı.",
        Operation.Decline => "Öneri reddedildi.",
        Operation.Dismiss => "Havale kapatıldı.",
        Operation.Restore => "Havale geri açıldı.",
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    internal static string? ConflictMessage(string? code) => code switch
    {
        "already-decided" => "Başka yerde yanıtlandı",
        "stale" => "Bilgi değişti, yenilendi",
        "matching-stopped" => "Banka bağlantısı durduruldu",
        "questions-off" => "Havale soruları kapalı",
        "wpf-customer-purged" => "Müşteri silinmiş; başka müşteri seçin",
        "client-update-required" => "Bu havale fazla ödeme içeriyor; uygulamayı güncelleyin ya da web panelinden onaylayın",
        "revert-window" => "Bu onayı hesap sahibi geri alabilir",
        _ => null
    };

    private static string FailureMessage(BankApiResult<BankDecisionResultDto> result) =>
        ConflictMessage(result.Code) ?? (result.Code switch
        {
            "submission-blocked" => "Havale kararı gönderilmedi. Bağlantıyı ve güncel listeyi kontrol edin.",
            "account-unavailable" or "invalid-license" => "Banka bağlantısı doğrulanamadı.",
            "bank-client-unavailable" => "Banka bağlantısı kullanılamıyor.",
            _ => result.Status switch
            {
                0 or 408 or >= 500 or (>= 200 and < 300) => Uncertain,
                400 => "Havale kararı geçersiz. Listeyi yenileyin.",
                401 => "Oturum doğrulanamadı. Yeniden giriş yapın.",
                403 => "Havale kararı için yetkiniz yok.",
                404 => "Havale bulunamadı.",
                409 => "Havale durumu değişti. Listeyi yenileyin.",
                _ => "Havale kararı tamamlanamadı. Listeyi yenileyin."
            }
        });
}
