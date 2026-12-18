namespace OrderDeck.Core.Sales;

/// <summary>Yanıt uygulanırken aynı yazma işleminde okunan stok alanları.
/// Ürün ve ücret bilgisi daima yerel etiketin oluşum değeridir.</summary>
internal class LabelStockRow
{
    public string? ProductId { get; set; }
    public long IsShippingFee { get; set; }
    public long IsTentativeBackup { get; set; }
    public long? CancelledAt { get; set; }
    public long? SyncedAt { get; set; }
    public long? StockSyncedAt { get; set; }
    public string? StockWaitLicenseId { get; set; }
    public long StockInReplica { get; set; }

    private bool HasStock => ProductId is not null && IsShippingFee == 0;
    private bool Settled => StockSyncedAt is not null && StockWaitLicenseId is null;

    // Gönderim düzeltmesi, komut ve akış aynı kuralı izler. İptal nedeni,
    // fiyat, baskı veya aynı yanıtın tekrarı süreyi yeniden başlatmaz.
    // Yerleşik satırdan çıkarken o anki düşüm StockInReplica'da kalır
    // (LabelRepository.CaptureStockInReplica ile aynı kural).
    public StockConfirmation Confirm(long now, Guid licenseId, long? cancelledAt, bool tentative,
        bool rejectedInsert = false)
    {
        if (rejectedInsert) return new(now, null, StockInReplica);

        var changed = HasStock && (CancelledAt != cancelledAt || (IsTentativeBackup != 0) != tentative);
        if (!changed && StockSyncedAt is { } first)
            return new(first, StockWaitLicenseId, StockInReplica);

        var inReplica = changed && Settled
            ? (CancelledAt is null && IsTentativeBackup == 0 ? 1 : 0)
            : StockInReplica;
        var pending = HasStock && !tentative;
        return new(now, pending ? licenseId.ToString("N") : null, inReplica);
    }
}

internal readonly record struct StockConfirmation(long StockSyncedAt, string? StockWaitLicenseId, long StockInReplica);
