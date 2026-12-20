namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// Yanıtı kaybolan geri almanın kalıcı onayı. Siparişle aynı işlemde yazılır ve siparişle silinir.
/// Yalnız karar, sürüm ve yok sayılan birimlerin kodları saklanır. Müşteri metni veya iptal nedeni içermez.
/// </summary>
public sealed class OrderUndoReceipt
{
    public Guid LicenseId { get; set; }
    public Guid OrderId { get; set; }
    public Guid ReplicaId { get; set; }
    public Guid OperationId { get; set; }
    public int SyncVersion { get; set; }
    public bool CancelAccepted { get; set; }
    public string? IgnoredJson { get; set; }
}
