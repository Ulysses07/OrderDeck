using System.IO;
using System.Net.Http;
using OrderDeck.App.Services.Sync;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.ViewModels;

/// <summary>Bir çekmecede açılan tek satır. Girişler ve devamlar UI iş parçacığında çalışır.</summary>
public sealed class BankTransferDecisionViewModel : ViewModelBase, IDisposable
{
    private readonly BankStateObservation _scope;
    private readonly Func<BankStateObservation?> _getCurrentScope;
    private readonly Func<bool> _isSelectionCurrent;
    private readonly Func<BankStateObservation, Guid, Guid, CancellationToken, Task<BankApiResult<BankRequestsDto>>> _getRequests;
    private readonly Func<BankStateObservation, string, CancellationToken,
        Task<BankApiResult<IReadOnlyList<BankCustomerHitDto>>>> _searchCustomers;
    private readonly Action<Guid>? _openLocalCustomer;
    private readonly CancellationToken _lifetime;
    private CancellationTokenSource? _requestRead;
    private CancellationTokenSource? _searchRead;
    private bool _inactive;
    private bool _initialized;
    private bool _hasValidDetails;
    private BankReceiptDto? _selectedReceipt;
    private string _searchText = "";

    public BankTransferDecisionViewModel(
        BankTransferItem item,
        BankStateObservation scope,
        Func<BankStateObservation?> getCurrentScope,
        Func<bool> isSelectionCurrent,
        Func<BankStateObservation, Guid, Guid, CancellationToken, Task<BankApiResult<BankRequestsDto>>> getRequests,
        Func<BankStateObservation, string, CancellationToken, Task<BankApiResult<IReadOnlyList<BankCustomerHitDto>>>> searchCustomers,
        Action<Guid>? openLocalCustomer = null,
        CancellationToken lifetime = default)
    {
        _scope = scope;
        _getCurrentScope = getCurrentScope;
        _isSelectionCurrent = isSelectionCurrent;
        _getRequests = getRequests;
        _searchCustomers = searchCustomers;
        _openLocalCustomer = openLocalCustomer;
        _lifetime = lifetime;

        var deleted = item.TransactionDeleted;
        OpenedItem = item with
        {
            DecisionRevision = deleted ? null : item.DecisionRevision,
            IbanMasked = deleted ? null : item.IbanMasked,
            Description = deleted || item.DescriptionPurged ? null : item.Description,
            DescriptionPurged = !deleted && item.DescriptionPurged,
            Proposal = deleted ? null : item.Proposal,
            ManualCustomer = deleted ? null : item.ManualCustomer,
            Layer = deleted ? null : item.Layer,
            Candidates = deleted ? [] : Freeze(item.Candidates),
            AskReasons = deleted ? [] : Freeze(item.AskReasons),
            Requests = !deleted && item.Requests is { Rows: not null, Receipts: not null, Allocations: not null } details
                ? details with
                {
                    Rows = Freeze(details.Rows),
                    Receipts = Freeze(details.Receipts),
                    Allocations = Freeze(details.Allocations)
                }
                : null,
            DismissReason = deleted ? null : item.DismissReason
        };

        Proposal = Customer.From(OpenedItem.Proposal);
        ManualCustomer = Customer.From(OpenedItem.ManualCustomer);
        PaymentCustomer = Customer.From(OpenedItem.Customer);
        Candidates = Freeze(OpenedItem.Candidates.Select(Customer.From).OfType<Customer>().DistinctBy(c => c.Id));
        if (CanReadDetails && OpenedItem.Requests is { } preview && ValidReceipts(preview.Receipts))
            Receipts = preview.Receipts;
    }

    public BankTransferItem OpenedItem { get; }
    public Guid LicenseId => _scope.LicenseId;
    public Customer? Proposal { get; }
    public Customer? ManualCustomer { get; }
    public Customer? PaymentCustomer { get; }
    public IReadOnlyList<Customer> Candidates { get; }
    public DateTime OccurredAtLocal => OpenedItem.OccurredAt.LocalDateTime;
    public string? TransactionNotice => OpenedItem.TransactionDeleted ? "Banka hareketi silindi"
        : OpenedItem.DescriptionPurged ? "Açıklama saklama süresi doldu" : null;

    public bool IsCurrent => CurrentScope() is not null;
    public bool CanReadDetails => HasDecisionDetails && CurrentScope()?.Bank is { Enabled: true, Stopped: false };
    public Customer? SelectedCustomer { get; private set; }
    public bool CanOpenLocalCustomer => _openLocalCustomer is not null && CardCustomer is not null && IsCurrent;
    public IReadOnlyList<Customer> SearchResults { get; private set; } = [];
    public IReadOnlyList<RequestChoice> Requests { get; private set; } = [];
    public IReadOnlyList<BankReceiptDto> Receipts { get; private set; } = [];
    public IReadOnlyList<BankAllocationRowDto> Allocations { get; private set; } = [];
    public bool RequestInProgress { get; private set; }
    public string? RequestNotice { get; private set; }
    public string? SearchNotice { get; private set; }

    private bool HasDecisionDetails => !OpenedItem.TransactionDeleted && OpenedItem.Decision is ("awaiting" or "unmatched")
        && _scope.Bank is { Enabled: true, Stopped: false };
    private Customer? CardCustomer => SelectedCustomer ?? PaymentCustomer;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value)) return;
            ClearSearch();
        }
    }

    public BankReceiptDto? SelectedReceipt
    {
        get => _selectedReceipt;
        set
        {
            if (value is not null && (!CanReadDetails || !Receipts.Contains(value))) return;
            if (!SetProperty(ref _selectedReceipt, value)) return;
            OnPropertyChanged(nameof(ConfirmLabel));
            OnPropertyChanged(nameof(CanConfirm));
            OnPropertyChanged(nameof(CanSelectRequests));
        }
    }

    public string ConfirmLabel => SelectedReceipt?.Status switch
    {
        "pending" => "Bu dekontu onayla",
        "approved" => "Bu dekontun havalesi",
        _ => "Evet"
    };

    public bool CanSelectRequests => SelectedReceipt?.Status != "approved";

    public bool CanConfirm => CanReadDetails && OpenedItem.Id != Guid.Empty && OpenedItem.DecisionRevision is >= 0
        && SelectedCustomer is not null && _hasValidDetails && !RequestInProgress;

    public sealed record ConfirmIntent(BankStateObservation Scope, Guid TransactionId, BankConfirmRequest Request)
    {
        public Guid LicenseId => Scope.LicenseId;
    }

    /// <summary>A5 için tıklama anındaki gövde. Çağıran kimliği üretir ve gönderim ömrünü yönetir.</summary>
    public bool TryBuildConfirm(Guid requestId, out ConfirmIntent? intent)
    {
        intent = null;
        if (requestId == Guid.Empty || !CanConfirm || SelectedCustomer is not { } customer) return false;

        var receipt = SelectedReceipt;
        IReadOnlyList<BankConfirmRequestRow> rows = receipt?.Status == "approved"
            ? []
            : Freeze(Requests.Where(row => row.IsSelected)
                .Select(row => new BankConfirmRequestRow(row.Row.RecordId, row.Row.Version)));
        intent = new(_scope, OpenedItem.Id, new BankConfirmRequest(customer.Id.ToString("N"),
            OpenedItem.DecisionRevision, requestId, receipt?.PaymentId, receipt?.Status, rows));
        return true;
    }

    public Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized || ct.IsCancellationRequested || !CanReadDetails) return Task.CompletedTask;
        _initialized = true;
        if (Proposal is not { } proposal || SelectedCustomer is not null) return Task.CompletedTask;

        // Sunucu yalnız awaiting satırda önerilen kişinin isteklerini listeye ekler.
        var embedded = OpenedItem.Decision == "awaiting" && ValidDetails(OpenedItem.Requests)
            ? OpenedItem.Requests : null;
        return SelectCustomerCoreAsync(proposal, embedded, ct);
    }

    public Task SelectCustomerAsync(Guid customerId, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || !CanReadDetails || customerId == Guid.Empty) return Task.CompletedTask;
        var customer = SearchResults.FirstOrDefault(c => c.Id == customerId)
            ?? (Proposal?.Id == customerId ? Proposal : null)
            ?? (ManualCustomer?.Id == customerId ? ManualCustomer : null)
            ?? Candidates.FirstOrDefault(c => c.Id == customerId)
            ?? (SelectedCustomer?.Id == customerId ? SelectedCustomer : null);
        return customer is null ? Task.CompletedTask : SelectCustomerCoreAsync(customer, null, ct);
    }

    public async Task SearchCustomersAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || !CanReadDetails) return;
        ClearSearch();
        var query = SearchText.Trim();
        if (query.Count(char.IsLetterOrDigit) < 2)
        {
            SetSearchNotice("En az iki harf veya rakam girin.");
            return;
        }

        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime);
        _searchRead = read;
        SetSearchNotice("Müşteriler aranıyor…");
        try
        {
            var result = await _searchCustomers(_scope, query, read.Token);
            if (!IsCurrentRead()) return;
            if (result is { Status: >= 200 and < 300, Value: { } hits })
            {
                SearchResults = Freeze(hits.Select(Customer.From).OfType<Customer>().DistinctBy(c => c.Id));
                OnPropertyChanged(nameof(SearchResults));
                SetSearchNotice(SearchResults.Count == 0 ? "Müşteri bulunamadı." : null);
            }
            else SetSearchNotice("Müşteri araması tamamlanamadı.");
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            if (IsCurrentRead()) SetSearchNotice("Müşteri araması tamamlanamadı.");
        }
        finally
        {
            if (_searchRead == read)
            {
                _searchRead = null;
                if (read.IsCancellationRequested && CanReadDetails) SetSearchNotice(null);
            }
        }

        bool IsCurrentRead() => _searchRead == read && !read.IsCancellationRequested && CanReadDetails;
    }

    public void OpenLocalCustomer()
    {
        if (CardCustomer is { } customer) OpenLocalCustomer(customer.Id);
    }

    internal void OpenLocalCustomer(Guid customerId)
    {
        if (IsCurrent) _openLocalCustomer?.Invoke(customerId);
    }

    /// <summary>Üst görünüm, seçim veya banka kapsamı değiştiğinde çağırır.</summary>
    public void RefreshContext()
    {
        if (!IsCurrent || (HasDecisionDetails && !CanReadDetails)) Dispose();
    }

    public void Dispose()
    {
        if (_inactive) return;
        _inactive = true;
        SelectedCustomer = null;
        CancelRead(ref _requestRead);
        ClearSearch();
        _searchText = "";
        OnPropertyChanged(nameof(SearchText));
        ClearDetails(null);
        OnPropertyChanged(nameof(SelectedCustomer));
        OnPropertyChanged(nameof(IsCurrent));
        OnPropertyChanged(nameof(CanReadDetails));
        OnPropertyChanged(nameof(CanOpenLocalCustomer));
    }

    private BankStateObservation? CurrentScope()
    {
        if (_inactive || _lifetime.IsCancellationRequested || _scope.Bank is not { WpfScopeVerified: true }
            || _scope.LicenseId == Guid.Empty || _scope.AccountId == Guid.Empty || _scope.ReplicaId == Guid.Empty
            || !_isSelectionCurrent()) return null;

        var current = _getCurrentScope();
        return current is { Bank.WpfScopeVerified: true }
            && current.LicenseId == _scope.LicenseId && current.AccountId == _scope.AccountId
            && current.AuthGeneration == _scope.AuthGeneration && current.ReplicaId == _scope.ReplicaId
            && current.LicenseGeneration == _scope.LicenseGeneration ? current : null;
    }

    private async Task SelectCustomerCoreAsync(Customer customer, BankRequestsDto? embedded, CancellationToken ct)
    {
        CancelRead(ref _requestRead);
        ClearSearch();
        SelectedCustomer = customer;
        ClearDetails(embedded is null ? "Ödeme istekleri yükleniyor…" : null);
        OnPropertyChanged(nameof(SelectedCustomer));
        OnPropertyChanged(nameof(CanOpenLocalCustomer));
        if (!CanReadDetails || ct.IsCancellationRequested) return;
        if (embedded is not null)
        {
            ApplyDetails(embedded);
            return;
        }

        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime);
        _requestRead = read;
        try
        {
            var result = await _getRequests(_scope, OpenedItem.Id, customer.Id, read.Token);
            if (!IsCurrentRead()) return;
            if (result is { Status: >= 200 and < 300, Value: { } details } && ValidDetails(details))
                ApplyDetails(details);
            else ClearDetails("Ödeme istekleri okunamadı.");
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            if (IsCurrentRead()) ClearDetails("Ödeme istekleri okunamadı.");
        }
        finally
        {
            if (_requestRead == read)
            {
                _requestRead = null;
                if (read.IsCancellationRequested && CanReadDetails) ClearDetails(null);
            }
        }

        bool IsCurrentRead() => _requestRead == read && !read.IsCancellationRequested && CanReadDetails;
    }

    private static bool ValidDetails(BankRequestsDto? details) =>
        details is { Rows: not null, Receipts: not null, Allocations: not null }
        && details.Rows.All(row => row is not null && row.RecordId != Guid.Empty && row.Version >= 0
            && row.State is "delivered" or "unconfirmed" && !string.IsNullOrWhiteSpace(row.ScopeKey)
            && row.RequestedAt != default)
        && details.Rows.DistinctBy(row => row.RecordId).Count() == details.Rows.Count
        && ValidReceipts(details.Receipts);

    private static bool ValidReceipts(IReadOnlyList<BankReceiptDto> receipts) => receipts.All(receipt =>
        receipt is not null && receipt.PaymentId != Guid.Empty && receipt.Status is "pending" or "approved"
        && receipt.PaidAt != default)
        && receipts.DistinctBy(receipt => receipt.PaymentId).Count() == receipts.Count;

    private void ApplyDetails(BankRequestsDto details)
    {
        Requests = Freeze(details.Rows.Select(row => new RequestChoice(row)));
        Receipts = Freeze(details.Receipts);
        Allocations = Freeze(details.Allocations.Where(allocation => allocation is not null));
        RequestInProgress = details.RequestInProgress;
        RequestNotice = details.RequestInProgress ? "Bu müşteriye ödeme isteği gönderiliyor."
            : Requests.Count == 0 ? "Bu müşterinin ödeme isteği bulunamadı." : null;
        _hasValidDetails = true;
        NotifyDetailsChanged();
    }

    private void ClearDetails(string? notice)
    {
        _hasValidDetails = false;
        Requests = [];
        Receipts = [];
        Allocations = [];
        SelectedReceipt = null;
        RequestInProgress = false;
        RequestNotice = notice;
        NotifyDetailsChanged();
    }

    private void NotifyDetailsChanged()
    {
        OnPropertyChanged(nameof(Requests));
        OnPropertyChanged(nameof(Receipts));
        OnPropertyChanged(nameof(Allocations));
        OnPropertyChanged(nameof(RequestInProgress));
        OnPropertyChanged(nameof(RequestNotice));
        OnPropertyChanged(nameof(CanConfirm));
    }

    private void ClearSearch()
    {
        CancelRead(ref _searchRead);
        SearchResults = [];
        OnPropertyChanged(nameof(SearchResults));
        SetSearchNotice(null);
    }

    private void SetSearchNotice(string? notice)
    {
        SearchNotice = notice;
        OnPropertyChanged(nameof(SearchNotice));
    }

    private static void CancelRead(ref CancellationTokenSource? read)
    {
        var previous = read;
        read = null;
        previous?.Cancel();
    }

    private static IReadOnlyList<T> Freeze<T>(IEnumerable<T>? items) =>
        items is null ? [] : Array.AsReadOnly(items.ToArray());

    public sealed record Customer(Guid Id, string? Username, string? Name, string? Platform)
    {
        public string Display
        {
            get
            {
                var display = string.Join(" · ", new[] { Username, Name, Platform }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
                return display.Length == 0 ? "Müşteri bilgisi bulunamadı" : display;
            }
        }

        internal static Customer? From(BankCustomerRef? row) => Create(row?.Id, row?.Username, null, row?.Platform);
        internal static Customer? From(BankCustomerHitDto? row) => Create(row?.Id, row?.Username, row?.Name, row?.Platform);

        private static Customer? Create(string? id, string? username, string? name, string? platform) =>
            Guid.TryParse(id, out var parsed) && parsed != Guid.Empty ? new(parsed, username, name, platform) : null;
    }

    public sealed class RequestChoice(BankRequestRowDto row) : ViewModelBase
    {
        private bool _isSelected = row.Selected;

        public BankRequestRowDto Row { get; } = row;
        public DateTime RequestedAtLocal => Row.RequestedAt.LocalDateTime;
        public DateTime? FinishedAtLocal => Row.FinishedAt?.LocalDateTime;
        public string StateLabel => Row.State == "delivered" ? "Teslim edildi" : "Teslimi doğrulanmadı";
        public string? Warnings => string.Join(" · ", new[]
        {
            Row.Unreliable ? "Güvenilmez" : null,
            Row.Expired ? "Süresi geçmiş" : null,
            Row.PaidLooking ? "Ödenmiş görünüyor" : null,
            Row.OverpaidLooking ? "Fazla ödenmiş görünüyor" : null
        }.OfType<string>()) is { Length: > 0 } warnings ? warnings : null;

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }
    }
}
