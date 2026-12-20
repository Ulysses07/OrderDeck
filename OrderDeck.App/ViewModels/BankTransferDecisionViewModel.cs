using System.IO;
using System.Net.Http;
using OrderDeck.App.Formatting;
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
    private BankCountDto? _lastPageCounts;
    private bool _receiptRefreshPending;
    private CancellationTokenSource? _searchRead;
    private bool _inactive;
    private bool _initialized;
    private bool _hasValidDetails;
    private bool _paymentFieldsOnly;
    private Customer? _pickedCustomer;
    private BankReceiptDto? _selectedReceipt;
    private IReadOnlyList<BankReceiptDto> _previewReceipts = [];
    private bool _updatingReceipts;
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
        _lastPageCounts = scope.Bank;
        _getCurrentScope = getCurrentScope;
        _isSelectionCurrent = isSelectionCurrent;
        _getRequests = getRequests;
        _searchCustomers = searchCustomers;
        _openLocalCustomer = openLocalCustomer;
        _lifetime = lifetime;

        _paymentFieldsOnly = item.TransactionDeleted || scope.Bank is not { Enabled: true, Stopped: false };
        if (_paymentFieldsOnly) item = BankTransfersViewModel.PaymentFieldsOnly(item);
        OpenedItem = item with
        {
            DecisionRevision = item.TransactionDeleted ? null : item.DecisionRevision,
            Description = item.DescriptionPurged ? null : item.Description,
            Candidates = Freeze(item.Candidates),
            AskReasons = Freeze(item.AskReasons),
            Requests = item.Requests is { Rows: not null, Receipts: not null, Allocations: not null } details
                ? details with
                {
                    Rows = Freeze(details.Rows),
                    Receipts = Freeze(details.Receipts),
                    Allocations = Freeze(details.Allocations)
                }
                : null
        };

        PaymentCustomer = Customer.From(OpenedItem.Customer);
        RefreshCustomerChoices();
        // Önerisiz havalede müşteri seçilene kadar ilk değerlendirme dekontunu gösterebilmek için.
        if (Proposal is null && CanReadDetails && OpenedItem.Requests is { } preview && ValidReceipts(preview.Receipts))
            Receipts = _previewReceipts = preview.Receipts;
    }

    public BankTransferItem OpenedItem { get; private set; }
    public Guid LicenseId => _scope.LicenseId;
    public Customer? Proposal { get; private set; }
    public Customer? ManualCustomer { get; private set; }
    public Customer? PaymentCustomer { get; }
    public IReadOnlyList<Customer> Candidates { get; private set; } = [];
    public DateTime OccurredAtLocal => OpenedItem.OccurredAt.LocalDateTime;
    public string? TransactionNotice => OpenedItem.TransactionDeleted ? "Banka hareketi silindi"
        : OpenedItem.DescriptionPurged ? "Açıklama saklama süresi doldu" : null;

    public bool IsCurrent => CurrentScope() is not null;
    internal bool CanWrite => CurrentScope() is { IsStale: false } && IsPostPending?.Invoke() != true;
    public bool CanReadDetails => !_paymentFieldsOnly && HasDecisionDetails
        && CurrentScope()?.Bank is { Enabled: true, Stopped: false };
    public bool CanSearchCustomers => CanReadDetails && DecisionBlockReason is null;
    public Customer? SelectedCustomer { get; private set; }
    public bool CanOpenLocalCustomer => _openLocalCustomer is not null && CardCustomer is not null && IsCurrent;
    public IReadOnlyList<Customer> SearchResults { get; private set; } = [];
    public IReadOnlyList<RequestChoice> Requests { get; private set; } = [];
    public IReadOnlyList<BankReceiptDto> Receipts { get; private set; } = [];
    public IReadOnlyList<BankAllocationRowDto> Allocations { get; private set; } = [];
    internal IReadOnlyList<BankAllocationRowDto> VerifiedAllocations { get; private set; } = [];
    internal bool IsReadingRequests => _requestRead is not null;
    internal int RequestReadVersion { get; private set; }
    public bool RequestInProgress { get; private set; }
    public string? RequestNotice { get; private set; }
    public string? SearchNotice { get; private set; }
    public string? DecisionBlockReason { get; private set; }
    internal Func<Task>? RefreshBankStateAsync { get; set; }
    // Çekmece kapandıktan sonra aynı kapsamdaki liste veya kabuk sonucu devralabilir.
    internal Func<bool>? IsPostOwnerCurrent { get; set; }
    internal Func<bool>? IsPostPending { get; set; }
    internal Action<bool>? PostActivityChanged { get; set; }
    internal BankStateObservation? PostScope { get; private set; }

    internal bool TryBeginPost()
    {
        if (CurrentScope() is not { IsStale: false } current || IsPostPending?.Invoke() == true) return false;
        // Onaylananlar açıkken sorular kapanmış olabilir. Geri alma bu anın izniyle başlar.
        PostScope = current;
        PostActivityChanged?.Invoke(true);
        return true;
    }

    // 401 yenilemesi çekmece kapandıktan sonra da tamamlanabilir.
    internal bool CanRetryPost() => PostScope?.CanSubmitTo(_getCurrentScope()) == true;

    internal void EndPost()
    {
        PostScope = null;
        PostActivityChanged?.Invoke(false);
    }

    internal event Action<Guid, Guid>? CustomerPurged;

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
        set => _ = SelectReceiptAsync(value);
    }

    internal Task SelectReceiptAsync(BankReceiptDto? receipt)
    {
        if (_updatingReceipts || receipt == SelectedReceipt || !CanReadDetails || DecisionBlockReason is not null
            || (receipt is not null && !Receipts.Contains(receipt))) return Task.CompletedTask;

        // İlk değerlendirmedeki dekont öneriden başka bir kişiye ait olabilir.
        if (receipt is { Status: "approved" } && Customer.From(receipt.Customer) is { } target)
            return SelectCustomerCoreAsync(target, null, default, receipt);

        // Geçici hedef yalnız bilinen onaylı dekontun bağı içindir. Ara seçimde de asıl hedefe dön.
        var previous = _pickedCustomer ?? Proposal;
        if (SelectedCustomer is { } current && previous?.Id != current.Id)
            return SelectCustomerCoreAsync(previous, null, default, receipt);

        SetReceipt(receipt);
        return Task.CompletedTask;
    }

    private void SetReceipt(BankReceiptDto? receipt)
    {
        if (!SetProperty(ref _selectedReceipt, receipt, nameof(SelectedReceipt))) return;
        OnPropertyChanged(nameof(ConfirmLabel));
        OnPropertyChanged(nameof(ReceiptNotice));
        OnPropertyChanged(nameof(CanConfirm));
        OnPropertyChanged(nameof(CanSelectRequests));
    }

    private bool NeedsReceiptCustomer => SelectedReceipt is { Status: "approved", Customer: null }
        && (SelectedCustomer is null || _pickedCustomer?.Id != SelectedCustomer.Id);

    public string? ReceiptNotice => NeedsReceiptCustomer
        ? "Dekontun müşterisi bilinmiyor. “Başka müşteri” ile müşteri seçin."
        : SelectedReceipt is null && Receipts.Any(receipt => receipt.Status == "approved")
            ? "“Evet” ile iki ayrı ödeme kaydedilir. Aynı ödemeyse dekontu seçip “Bu dekontun havalesi” düğmesini kullanın."
            : null;

    public string ConfirmLabel => SelectedReceipt?.Status switch
    {
        "pending" => "Bu dekontu onayla",
        "approved" => "Bu dekontun havalesi",
        _ => "Evet"
    };

    public bool CanSelectRequests => SelectedReceipt?.Status != "approved";

    public bool CanConfirm => DecisionBlockReason is null && CanReadDetails && CanWrite
        && OpenedItem.Id != Guid.Empty && OpenedItem.DecisionRevision is >= 0
        && SelectedCustomer is not null && !NeedsReceiptCustomer && _hasValidDetails && !RequestInProgress
        && _requestRead is null;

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

        // İstek sürümleri ve ilk seçimler listeden gelir. Tahsisleri ayrıca müşteri yanıtıyla doğrula.
        var embedded = OpenedItem.Decision == "awaiting" && ValidDetails(OpenedItem.Requests)
            ? OpenedItem.Requests : null;
        return SelectCustomerCoreAsync(proposal, embedded, ct);
    }

    public Task SelectCustomerAsync(Guid customerId, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || !CanReadDetails || DecisionBlockReason is not null || customerId == Guid.Empty)
            return Task.CompletedTask;
        var customer = SearchResults.FirstOrDefault(c => c.Id == customerId)
            ?? (Proposal?.Id == customerId ? Proposal : null)
            ?? (ManualCustomer?.Id == customerId ? ManualCustomer : null)
            ?? Candidates.FirstOrDefault(c => c.Id == customerId)
            ?? (SelectedCustomer?.Id == customerId ? SelectedCustomer : null);
        if (customer is null) return Task.CompletedTask;
        var receipt = NeedsReceiptCustomer ? SelectedReceipt : null;
        _pickedCustomer = customer;
        return SelectCustomerCoreAsync(customer, null, ct, receipt);
    }

    public async Task SearchCustomersAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || !CanSearchCustomers) return;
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
            else if (result.Status == 409 && BankTransferDecisionActions.ConflictMessage(result.Code) is { } message)
                await HandleReadConflictAsync(result.Code, message);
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

        bool IsCurrentRead() => _searchRead == read && !read.IsCancellationRequested && CanSearchCustomers;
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
        if (CurrentScope() is not { } current)
        {
            Dispose();
            return;
        }
        OnPropertyChanged(nameof(CanConfirm));
        if (current.Bank is not { Enabled: true, Stopped: false })
        {
            ClearTransactionFields();
            if (HasDecisionDetails) Dispose();
        }
    }

    private void ClearTransactionFields()
    {
        if (_paymentFieldsOnly) return;
        _paymentFieldsOnly = true;
        _previewReceipts = [];
        OpenedItem = BankTransfersViewModel.PaymentFieldsOnly(OpenedItem);
        RefreshCustomerChoices();
        OnPropertyChanged(nameof(TransactionNotice));
        OnPropertyChanged(nameof(CanReadDetails));
        OnPropertyChanged(nameof(CanSearchCustomers));
    }

    private void RefreshCustomerChoices()
    {
        Proposal = Customer.From(OpenedItem.Proposal);
        ManualCustomer = Customer.From(OpenedItem.ManualCustomer);
        Candidates = Freeze(OpenedItem.Candidates.Select(Customer.From).OfType<Customer>().DistinctBy(c => c.Id));
        OnPropertyChanged(nameof(OpenedItem));
        OnPropertyChanged(nameof(Proposal));
        OnPropertyChanged(nameof(ManualCustomer));
        OnPropertyChanged(nameof(Candidates));
    }

    // Başlamış yazımın sonucunu teslim edebilmek için çekmecenin ömrünü kesme.
    internal void OnListReadFailed() =>
        BlockDecisions("Havale listesi okunamadı. Listeyi yenileyip havaleyi yeniden seçin.");

    internal void OnPageRead(BankTransferPage page, BankCountDto counts)
    {
        if (!CanReadDetails || DecisionBlockReason is not null || SelectedCustomer is not { } customer) return;
        var countsChanged = _lastPageCounts?.Awaiting != counts.Awaiting || _lastPageCounts?.Unmatched != counts.Unmatched;
        _lastPageCounts = counts;
        if (_requestRead is not null)
        {
            // Bekleyen müşteri okumasının ardından en fazla bir kez daha doğrula.
            _receiptRefreshPending = true;
            return;
        }
        if (!_hasValidDetails) return;

        // İlk sayfa yalnız değişiklik işaretidir. Açık havale sonraki sayfalarda da olabilir.
        var row = page.Items.FirstOrDefault(item => item.Id == OpenedItem.Id);
        if (row is { Decision: "awaiting", Requests: { Receipts: not null, Allocations: not null } listed }
            && Customer.From(row.Proposal)?.Id == customer.Id)
        {
            RemoveStaleAllocations(listed);
            if (!countsChanged && listed.RequestInProgress == RequestInProgress && Receipts.SequenceEqual(listed.Receipts))
                return;
        }

        _ = ReadRequestsAsync(customer, null, default, receiptsOnly: true);
    }

    // Onay çekmecesi açıkken başka bir PC tahsisi geri alabilir. Açılıştaki
    // istekleri ve seçimleri koru, yalnız artık doğrulanamayan tahsisleri düşür.
    private void RemoveStaleAllocations(BankRequestsDto current)
    {
        if (Allocations.Count == 0) return;
        var remaining = VerifiedAllocations.Intersect(current.Allocations).ToArray();
        if (remaining.Length == Allocations.Count) return;
        Allocations = VerifiedAllocations = Array.AsReadOnly(remaining);
        OnPropertyChanged(nameof(Allocations));
    }

    private void UpdateReceipts(BankRequestsDto details)
    {
        RemoveStaleAllocations(details);
        var receipts = details.Receipts;
        var selected = SelectedReceipt;
        var confirmed = selected is null ? null : FindReceipt(receipts, selected);
        if (selected is not null && confirmed is null)
        {
            _previewReceipts = Freeze(_previewReceipts.Where(r => r.PaymentId != selected.PaymentId));
            InvalidateDetails("Dekont bilgisi değişti. Listeyi yenileyip yeniden seçin.");
            return;
        }

        // Açılış sürümü ve operatörün işaretlediği istekler aynı kalır.
        if (RequestInProgress != details.RequestInProgress)
        {
            RequestInProgress = details.RequestInProgress;
            UpdateRequestNotice();
            OnPropertyChanged(nameof(RequestInProgress));
            OnPropertyChanged(nameof(RequestNotice));
            OnPropertyChanged(nameof(CanConfirm));
        }
        if (Receipts.SequenceEqual(receipts)) return;
        // ItemsSource değişirken ListBox'ın geçici boş seçimini operatör kararı sayma.
        _updatingReceipts = true;
        try
        {
            Receipts = Freeze(receipts);
            _selectedReceipt = confirmed;
            OnPropertyChanged(nameof(Receipts));
            OnPropertyChanged(nameof(SelectedReceipt));
            OnPropertyChanged(nameof(ReceiptNotice));
        }
        finally { _updatingReceipts = false; }
    }

    private void InvalidateDetails(string message)
    {
        _hasValidDetails = false;
        // Bu seçim artık satış turunda doğrulanmayacak. Açık onay eski tahsisi kullanamasın.
        Allocations = VerifiedAllocations = [];
        OnPropertyChanged(nameof(Allocations));
        RequestNotice = message;
        OnPropertyChanged(nameof(RequestNotice));
        OnPropertyChanged(nameof(CanConfirm));
    }

    private void BlockDecisions(string reason)
    {
        DecisionBlockReason = reason;
        ClearSearch();
        OnPropertyChanged(nameof(DecisionBlockReason));
        OnPropertyChanged(nameof(CanSearchCustomers));
        OnPropertyChanged(nameof(CanConfirm));
    }

    public void Dispose()
    {
        if (_inactive) return;
        _inactive = true;
        _pickedCustomer = null;
        SelectedCustomer = null;
        CancelRequestRead();
        _previewReceipts = [];
        EndCustomerSearch();
        ClearDetails(null);
        OnPropertyChanged(nameof(SelectedCustomer));
        OnPropertyChanged(nameof(IsCurrent));
        OnPropertyChanged(nameof(CanReadDetails));
        OnPropertyChanged(nameof(CanSearchCustomers));
        OnPropertyChanged(nameof(CanOpenLocalCustomer));
    }

    private BankStateObservation? CurrentScope()
    {
        if (_inactive || _lifetime.IsCancellationRequested || _scope.Bank is not { WpfScopeVerified: true }
            || _scope.LicenseId == Guid.Empty || _scope.AccountId == Guid.Empty || _scope.ReplicaId == Guid.Empty
            || !_isSelectionCurrent()) return null;

        var current = _getCurrentScope();
        return BankShippingStepsViewModel.IsScopeCurrent(_scope, current) ? current : null;
    }

    private Task SelectCustomerCoreAsync(Customer? customer, BankRequestsDto? embedded, CancellationToken ct,
        BankReceiptDto? expectedReceipt = null)
    {
        CancelRequestRead();
        ClearSearch();
        SelectedCustomer = customer;
        if (customer is null && expectedReceipt is { Customer: null } && !_previewReceipts.Contains(expectedReceipt))
            _previewReceipts = Freeze(_previewReceipts.Where(r => r.PaymentId != expectedReceipt.PaymentId).Append(expectedReceipt));
        ClearDetails(customer is not null ? "Ödeme istekleri yükleniyor…" : null,
            customer is null ? _previewReceipts : null);
        OnPropertyChanged(nameof(SelectedCustomer));
        OnPropertyChanged(nameof(CanOpenLocalCustomer));
        if (customer is null)
        {
            if (expectedReceipt is not null && Receipts.Contains(expectedReceipt)) SetReceipt(expectedReceipt);
            return Task.CompletedTask;
        }
        if (!CanReadDetails || ct.IsCancellationRequested) return Task.CompletedTask;
        return ReadRequestsAsync(customer, expectedReceipt, ct, receiptsOnly: false, embedded);
    }

    private void CancelRequestRead()
    {
        _receiptRefreshPending = false;
        if (_requestRead is null) return;
        CancelRead(ref _requestRead);
        OnPropertyChanged(nameof(IsReadingRequests));
    }

    private async Task ReadRequestsAsync(Customer customer, BankReceiptDto? expectedReceipt, CancellationToken ct,
        bool receiptsOnly, BankRequestsDto? embedded = null)
    {
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime);
        _requestRead = read;
        RequestReadVersion++;
        OnPropertyChanged(nameof(IsReadingRequests));
        if (receiptsOnly) OnPropertyChanged(nameof(CanConfirm));
        try
        {
            var result = await _getRequests(_scope, OpenedItem.Id, customer.Id, read.Token);
            if (!IsCurrentRead()) return;
            if (result is { Status: >= 200 and < 300, Value: { } details } && ValidDetails(details))
            {
                if (receiptsOnly) UpdateReceipts(details);
                else ApplyDetails(details, expectedReceipt, embedded);
            }
            else if (result.Status == 409 && BankTransferDecisionActions.ConflictMessage(result.Code) is { } message)
                await HandleReadConflictAsync(result.Code, message);
            else ReadFailed();
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            if (IsCurrentRead()) ReadFailed();
        }
        finally
        {
            if (_requestRead == read)
            {
                _requestRead = null;
                var pending = _receiptRefreshPending;
                _receiptRefreshPending = false;
                if (read.IsCancellationRequested && CanReadDetails) ClearDetails(null);
                else if (pending && _hasValidDetails && CanReadDetails && DecisionBlockReason is null)
                    _ = ReadRequestsAsync(customer, null, default, receiptsOnly: true);
                OnPropertyChanged(nameof(IsReadingRequests));
                OnPropertyChanged(nameof(CanConfirm));
            }
        }

        bool IsCurrentRead() => _requestRead == read && !read.IsCancellationRequested && CanReadDetails;
        void ReadFailed()
        {
            if (receiptsOnly) BlockDecisions("Dekontlar okunamadı. Listeyi yenileyip havaleyi yeniden seçin.");
            else ClearDetails("Ödeme istekleri okunamadı.");
        }
    }

    private async Task HandleReadConflictAsync(string? code, string message)
    {
        var closed = code is "matching-stopped" or "questions-off";
        if (closed)
        {
            BlockDecisions(message);
            ClearTransactionFields();
        }
        else if (code == "wpf-customer-purged" && SelectedCustomer is { } removed)
        {
            // Aynı silinmiş kaydı öneriden veya aday listesinden yeniden seçtirme.
            OpenedItem = WithoutCustomer(OpenedItem, removed.Id);
            RefreshCustomerChoices();
            CustomerPurged?.Invoke(OpenedItem.Id, removed.Id);
        }
        CancelRequestRead();
        _previewReceipts = [];
        ClearSearch();
        _pickedCustomer = null;
        SelectedCustomer = null;
        ClearDetails(closed ? null : message);
        OnPropertyChanged(nameof(SelectedCustomer));
        OnPropertyChanged(nameof(CanOpenLocalCustomer));
        if (closed && IsCurrent && RefreshBankStateAsync is { } refresh) await refresh();
    }

    internal static BankTransferItem WithoutCustomer(BankTransferItem item, Guid id) => item with
    {
        Proposal = Customer.From(item.Proposal)?.Id == id ? null : item.Proposal,
        ManualCustomer = Customer.From(item.ManualCustomer)?.Id == id ? null : item.ManualCustomer,
        Candidates = Freeze(item.Candidates.Where(row => Customer.From(row)?.Id != id)),
        Requests = null
    };

    private static bool ValidDetails(BankRequestsDto? details) =>
        details is { Rows: not null, Receipts: not null, Allocations: not null }
        && details.Rows.All(row => row is not null && row.RecordId != Guid.Empty && row.Version >= 0
            && row.State is "delivered" or "unconfirmed" && !string.IsNullOrWhiteSpace(row.ScopeKey)
            && row.RequestedAt != default)
        && details.Rows.DistinctBy(row => row.RecordId).Count() == details.Rows.Count
        && ValidReceipts(details.Receipts);

    private static bool ValidReceipts(IReadOnlyList<BankReceiptDto> receipts) => receipts.All(receipt =>
        receipt is not null && receipt.PaymentId != Guid.Empty && receipt.Status is "pending" or "approved"
        && receipt.PaidAt != default && (receipt.Customer is null || Customer.From(receipt.Customer) is not null))
        && receipts.DistinctBy(receipt => receipt.PaymentId).Count() == receipts.Count;

    private static BankReceiptDto? FindReceipt(IReadOnlyList<BankReceiptDto> receipts, BankReceiptDto expected) =>
        receipts.FirstOrDefault(receipt => receipt.PaymentId == expected.PaymentId && receipt.Status == expected.Status
            && Customer.From(receipt.Customer)?.Id == Customer.From(expected.Customer)?.Id);

    private void UpdateRequestNotice() =>
        RequestNotice = RequestInProgress ? "Bu müşteriye ödeme isteği gönderiliyor."
            : Requests.Count == 0 ? "Bu müşterinin ödeme isteği bulunamadı." : null;

    private void ApplyDetails(BankRequestsDto details, BankReceiptDto? expectedReceipt, BankRequestsDto? embedded)
    {
        BankReceiptDto? confirmed = null;
        if (expectedReceipt is not null)
        {
            confirmed = FindReceipt(details.Receipts, expectedReceipt);
            if (confirmed is null)
            {
                // Kaybolan veya değişen dekontu sessizce düz Evet'e dönüştürme.
                ClearDetails("Dekont bilgisi değişti. Listeyi yenileyip yeniden seçin.");
                return;
            }
            if (confirmed.Status == "approved" && Customer.From(confirmed.Customer) is { } customer)
            {
                SelectedCustomer = customer;
                OnPropertyChanged(nameof(SelectedCustomer));
            }
        }

        var opening = embedded ?? details;
        Requests = Freeze(opening.Rows.Select(row => new RequestChoice(row)));
        Receipts = Freeze(details.Receipts);
        Allocations = Freeze(opening.Allocations.Where(allocation => allocation is not null));
        // Açılış listesini koru, ancak iki yanıtta da aynı kalan satır geri alınabilir.
        VerifiedAllocations = embedded is null ? Allocations : Freeze(Allocations.Intersect(details.Allocations));
        RequestInProgress = details.RequestInProgress;
        UpdateRequestNotice();
        NotifyDetailsChanged();
        SetReceipt(confirmed);
        _hasValidDetails = true;
        OnPropertyChanged(nameof(CanConfirm));
    }

    private void ClearDetails(string? notice, IReadOnlyList<BankReceiptDto>? preview = null)
    {
        _hasValidDetails = false;
        Requests = [];
        Receipts = preview ?? [];
        Allocations = VerifiedAllocations = [];
        SetReceipt(null);
        RequestInProgress = false;
        RequestNotice = notice;
        NotifyDetailsChanged();
    }

    private void NotifyDetailsChanged()
    {
        OnPropertyChanged(nameof(Requests));
        OnPropertyChanged(nameof(Receipts));
        OnPropertyChanged(nameof(ReceiptNotice));
        OnPropertyChanged(nameof(Allocations));
        OnPropertyChanged(nameof(RequestInProgress));
        OnPropertyChanged(nameof(RequestNotice));
        OnPropertyChanged(nameof(CanConfirm));
    }

    internal void EndCustomerSearch()
    {
        ClearSearch();
        SetProperty(ref _searchText, "", nameof(SearchText));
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
                // Username sunucunun gösterim alanıdır (handle). Eski sunucu ham kullanıcı adını yollar: YouTube
                // kanal kimliği ekrana basılmaz, yer tutucu basılır (CustomerIdentityText.ServerHandle).
                var display = string.Join(" · ", new[] { CustomerIdentityText.ServerHandle(Platform, Username), Name, Platform }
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
