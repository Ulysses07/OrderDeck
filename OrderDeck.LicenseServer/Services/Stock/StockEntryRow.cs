using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Stock;

/// <summary>
/// "Giriş" (mal kabul) hareketinin tek kurucusu (§6.1.9, §6.1.12): panelin giriş ucu
/// (<c>CreateEntry</c>) ile yeni ürün ucu aynı satırı kurar. İş zamanı ile yazılma anı
/// aynıdır (<c>OccurredAt = CreatedAt = now</c>); sipariş bağı yoktur.
/// </summary>
public static class StockEntryRow
{
    public static StockMovement Create(Guid licenseId, Guid productId, Guid? productVariantId, int quantity,
        string? note, Guid? requestId, Guid? operatorId, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        LicenseId = licenseId,
        RequestId = requestId,
        ProductId = productId,
        ProductVariantId = productVariantId,
        Quantity = quantity,
        Reason = StockMovementReason.Entry,
        Note = note,
        OccurredAt = now,
        CreatedAt = now,
        CreatedByOperatorId = operatorId,
    };
}
