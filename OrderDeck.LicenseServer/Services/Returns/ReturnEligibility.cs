using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Returns;

/// <summary>
/// İadeye uygunluğun tek kuralı (iade planı 2026-12-16 G23). Liste (<see cref="ReturnQueries.OptionsAsync"/>) ve kayıt
/// (G28, S10 kilidi altında yeniden) aynı koşulları kullanır; biri değişip öbürü eskimez. Saf işlevlerdir: okumaz,
/// yazmaz. Siparişin hangi müşteriye ait olduğu (asıl kayıt ve birleşmiş kopyaları) çağıranın süzgecidir.
/// </summary>
public static class ReturnEligibility
{
    /// <summary>
    /// Sipariş iade edilebilir mi: aynı lisansın <b>bağlı olduğu</b> dosyası <see cref="ShipmentStatus.Shipped"/>, iade
    /// bağı boş (sipariş bir adettir, iadesi tektir), kargo ücreti satırı ve geçici yedek değil, kargo öncesi iptal
    /// olarak sınıflanmamış. Kargodan sonra iptal ve sınıfı boş eski iptal kargolu satırda uygundur (alacak 0 ₺, G08);
    /// yalnız kargo öncesi olduğu doğrulanmış iptal (<see cref="StockCancellation.BeforeShipment"/>) dışarıda kalır.
    /// Pending, Held ve RecipientPays dosyası, bağsız sipariş ve başka lisansın dosyası uygun değildir.
    /// </summary>
    /// <param name="order">Sipariş.</param>
    /// <param name="shipment">Siparişin <see cref="Order.ShipmentId"/>'siyle okunan dosya; bulunamadıysa null.</param>
    public static bool Allows(Order order, Shipment? shipment) =>
        shipment is not null
        && order.ShipmentId is { } shipmentId && shipmentId == shipment.Id
        && shipment.LicenseId == order.LicenseId
        && shipment.Status == ShipmentStatus.Shipped
        && order.ReturnBatchId is null
        && !order.IsShippingFee
        && !order.IsTentativeBackup
        && order.StockCancellation != StockCancellation.BeforeShipment;

    /// <summary>
    /// Ürün bağı boş kesin yedek: aslı doğrulanmadan (S02, <c>BackupProductLink</c>) iadesi kesinleşemez, listede
    /// görünmez. Koşul <see cref="Order.ParentOrderId"/>'den bağımsızdır: ebeveynsiz v1 yedeği de bu sınıftadır. Shipped
    /// bağı ürün kanıtı değildir. Ürün geneline bağlı yedek ve yedek olmayan ürünsüz satış bu sınıfa girmez.
    /// </summary>
    public static bool RequiresBackupProduct(Order order) =>
        order.IsBackupPromoted && !order.IsTentativeBackup && !order.IsShippingFee && order.ProductId is null;

    /// <summary>
    /// <see cref="RequiresBackupProduct"/> yedeğinin kayıtlı ve çelişkisiz ebeveyn kimliği; yoksa null. Ebeveyn boş, boş
    /// GUID ya da yedeğin kendisiyse, ürün boşken varyant doluysa ya da yedeğin yayını yoksa bağ doğrulanamaz. Eksik bağ
    /// istemciden alınmaz, koddan veya müşteriden çıkarılmaz (S02 <c>CanFill</c> ile aynı koşullar).
    /// </summary>
    public static Guid? RecordedParentOf(Order backup) =>
        backup.ParentOrderId is { } parent && parent != Guid.Empty && parent != backup.Id
        && backup.ProductVariantId is null
        && backup.SessionId is { } session && session != Guid.Empty
            ? parent
            : null;

    /// <summary>
    /// <paramref name="parent"/>, <paramref name="backup"/>'ın kayıtlı ebeveyni olarak ürününü kanıtlayabilir mi: aynı
    /// lisans ve yayında, kendisi yedek, ücret ya da aday olmayan, ebeveynsiz ve ürüne bağlı asıl satış (S02
    /// <c>IsParent</c> ile aynı koşullar). Asıl iptalli olsa da kanıttır. Ürünün ve varyantın lisansta var olduğu ayrıca
    /// katalogdan doğrulanır.
    /// </summary>
    public static bool IsBackupParent(Order backup, Order parent) =>
        RecordedParentOf(backup) is { } parentId && parent.Id == parentId
        && parent.LicenseId == backup.LicenseId && parent.SessionId == backup.SessionId
        && !parent.IsShippingFee && !parent.IsBackupPromoted && !parent.IsTentativeBackup
        && parent.ParentOrderId is null && parent.ProductId is not null;
}
