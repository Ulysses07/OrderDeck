using System.Text.Json.Serialization;

namespace OrderDeck.Licensing.Api.Models;

// Tel kayıtları LicenseServer/Controllers/Panel/ShippingStepDtos.cs ile eşleşir.
public sealed record ShippingStepListDto(IReadOnlyList<ShippingStepItemDto> Items);

public sealed record ShippingStepItemDto(
    Guid Id,
    int Version,
    string State,
    string? Reason,
    string? Decision,
    Guid PaymentId,
    decimal Amount,
    BankCustomerRef Customer,
    ShippingStepShipmentDto? Shipment,
    int OrderCount,
    bool Live,
    bool Selectable,
    IReadOnlyList<string> AllowedDecisions,
    decimal? Debt,
    decimal? Pool,
    DateTimeOffset StateChangedAt);

public sealed record ShippingStepShipmentDto(Guid Id, int Version, string Status, decimal Amount);

public sealed record ShippingCandidatesDto(
    int StepVersion,
    string Reason,
    decimal Payment,
    ShippingRulesDto Shipping,
    IReadOnlyList<ShippingStreamDto> Streams,
    IReadOnlyList<ShippingCandidateDto> Orders,
    ShippingPreMarkDto? PreMarked,
    decimal? ShortBy,
    ShippingPrefixDto? OldestPrefix,
    ShippingLastStreamDto? LastStream);

public sealed record ShippingStreamDto(Guid Id, DateTimeOffset StartedAt, bool Live, int OrderCount, decimal Total);

public sealed record ShippingCandidateDto(
    Guid Id,
    int Version,
    string CustomerId,
    string Platform,
    string? Code,
    decimal Price,
    Guid StreamId,
    bool IsShippingFee,
    bool InRequest,
    bool UnallocatedRequest,
    bool PaidRequest,
    bool Blocked,
    bool Live,
    // Spec 2026-12-21 §9.2: siparişin hesabının tanıtıcısı; sunucu yalnız adaylar birden çok müşteri satırından
    // geliyorsa doldurur, silinmiş üyede "(silinmiş hesap)". Eski sunucu göndermez.
    string? Handle = null);

public sealed record ShippingPreMarkDto(string Kind, IReadOnlyList<Guid> OrderIds);

public sealed record ShippingRulesDto(decimal? Threshold, decimal? Fee, bool RecipientPays);

public sealed record ShippingPrefixDto(int OrderCount, decimal ProductTotal, decimal Fee);

public sealed record ShippingLastStreamDto(Guid StreamId, decimal ProductTotal, decimal Fee, decimal Difference);

// Seçimsiz kararda orderIds atlanır. Boş dizi, seçimli kararda açıkça boş seçimdir.
public sealed record ShippingDecideRequest(
    string? Decision,
    int? StepVersion,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ShipmentVersion,
    Guid? RequestId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ShippingOrderTokenDto>? OrderIds);

public sealed record ShippingOrderTokenDto(Guid? Id, int? Version);

public sealed record ShippingDecideResultDto(
    string State,
    string? Reason,
    int StepVersion,
    bool Stored,
    bool Shipped,
    Guid? ShipmentId,
    int? ShipmentVersion,
    decimal? Pool,
    string CustomerKey,
    string? Decision,
    decimal? Difference,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? ShippedPool = null);
