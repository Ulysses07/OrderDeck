using System.Text.Json.Serialization;

namespace OrderDeck.Licensing.Api.Models;

// Banka uçlarının tel kayıtları. Müşteri referansları sunucunun gönderdiği projeksiyon kimliğini dize olarak korur.
public sealed record BankCountDto(
    bool Enabled,
    bool Stopped,
    bool Revertable,
    int Awaiting,
    int Unmatched,
    DateTimeOffset? LastBankDataAt,
    int StuckCount,
    int ShippingPending,
    bool FeedStale,
    bool WpfScopeVerified = false);

public sealed record BankTransferPage(IReadOnlyList<BankTransferItem> Items, string? NextCursor);

public sealed record BankTransferItem(
    Guid Id,
    int? DecisionRevision,
    string Decision,
    decimal Amount,
    DateTimeOffset OccurredAt,
    string? IbanMasked,
    string? Description,
    bool DescriptionPurged,
    BankCustomerRef? Proposal,
    BankCustomerRef? ManualCustomer,
    string? Layer,
    IReadOnlyList<BankCustomerRef> Candidates,
    IReadOnlyList<BankAskReasonDto> AskReasons,
    BankRequestsDto? Requests,
    string? DismissReason,
    DateTimeOffset? DecidedAt,
    string? ApprovalSource,
    string? ApprovedBy,
    Guid? PaymentId,
    BankCustomerRef? Customer,
    bool TransactionDeleted,
    string? ShipmentState,
    string? ShipmentReason,
    decimal? ShipmentDifference);

public sealed record BankAskReasonDto(string Code, string Text);

public sealed record BankRequestsDto(
    bool RequestInProgress,
    IReadOnlyList<BankRequestRowDto> Rows,
    IReadOnlyList<BankReceiptDto> Receipts,
    IReadOnlyList<BankAllocationRowDto> Allocations);

public sealed record BankAllocationRowDto(Guid Id, Guid RecordId, string Kind, decimal Amount,
    string? ScopeKey = null, DateTimeOffset? RequestedAt = null);

public sealed record BankRequestRowDto(
    Guid RecordId,
    int Version,
    string ScopeKey,
    string State,
    decimal? Requested,
    decimal? Effective,
    decimal? Remaining,
    DateTimeOffset RequestedAt,
    DateTimeOffset? FinishedAt,
    bool Unreliable,
    bool Expired,
    bool PaidLooking,
    bool OverpaidLooking,
    bool Selected);

public sealed record BankReceiptDto(Guid PaymentId, string Status, decimal Amount, DateTimeOffset PaidAt, BankCustomerRef? Customer);

public sealed record BankCustomerRef(string Id, string? Username, string? Platform);

public sealed record BankCustomerSearchRequest(string? Q);

public sealed record BankCustomerHitDto(string Id, string Username, string? Name, string Platform);

public sealed record BankDecisionRequest(int? DecisionRevision, Guid? RequestId);

public sealed record BankDismissRequest(string? Reason, string? Note, int? DecisionRevision, Guid? RequestId);

public sealed record BankDecisionResultDto(string Decision, int DecisionRevision);

public sealed record BankConfirmRequest(
    string? WpfCustomerId,
    int? DecisionRevision,
    Guid? RequestId,
    Guid? ReceiptPaymentId,
    string? ReceiptStatus,
    IReadOnlyList<BankConfirmRequestRow>? PaymentRequests,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? ShownOverpayment = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? ShownRemaining = null);

public sealed record BankConfirmRequestRow(Guid? Id, int? Version);

public sealed record BankRevertRequest(string? Reason, int? DecisionRevision, Guid? RequestId);

public sealed record BankRevertResultDto(string? Decision, int? DecisionRevision, string PaymentStatus,
    bool ShipmentDecisionKept, bool Shipped, bool RecipientPaysFlagSet);

/// <summary>HTTP yanıtının gerçek kodu. HTTP yanıtı yoksa (ağ kesintisi veya yerel ret) durum 0'dır.</summary>
public sealed record BankApiResult<T>(T? Value, int Status, string? Code) where T : class;
