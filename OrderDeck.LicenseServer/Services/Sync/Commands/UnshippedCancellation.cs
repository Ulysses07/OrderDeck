using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Sync.Commands;

/// <summary>
/// Kargoya çıkmamış satırların toplu iptalinde "iptal edilebilir satır" kuralı (plan 2026-12-18 D10, tasarım §6 "Toplu
/// iptalin sunucu yolu"). Kartın okuması (<c>GET api/panel/customers/{customerId}/sales-actions</c>) ve kilit altındaki
/// iptal (<c>cancel-unshipped</c>, D11) aynı kuralı kullanır: satır iptal edilmemiş, kargo ücreti ve geçici yedek değil,
/// yayını devredilmiş, dosyası yok ya da kargoya verilmemiş (<see cref="ShipmentStatus.Shipped"/> değil). Kişi
/// (asıl ve kopya kayıtları) ve lisans sınırı çağıranındır.
/// </summary>
public static class UnshippedCancellation
{
    /// <summary>Bir okumada ve bir toplu iptalde en çok satır.</summary>
    public const int MaxOrders = 500;

    /// <summary>
    /// Satır iptal edilebilir mi. <paramref name="session"/> siparişin yayını (yoksa null: yayınsız satır iptal
    /// edilemez), <paramref name="shipment"/> siparişin bağlı dosyası (bağsızsa ya da dosya bulunmuyorsa null). Yayın ve
    /// dosya siparişin kendi lisansında olmalı; devredilmemiş (canlı ya da devrediliyor) yayının satırı uymaz. Bağlı dosya
    /// bulunmuyorsa satır bağsız sayılır (<c>Orders.ShipmentId</c> yabancı anahtar değildir; <see cref="Candidates"/>'in SQL
    /// kuralı da öyle): bu yüzden çağıran, satırın bağlı dosyasını yükleyip vermelidir. Toplu iptal bağlı bütün dosyaları
    /// müşterinin kargo kilidi altında yükler.
    /// </summary>
    public static bool IsEligible(Order order, StreamSession? session, Shipment? shipment) =>
        order.CancelledAt is null
        && !order.IsShippingFee
        && !order.IsTentativeBackup
        && session is not null
        && session.Id == order.SessionId
        && session.LicenseId == order.LicenseId
        && session.ReleasedAt is not null
        && (shipment is null
            || (shipment.Id == order.ShipmentId
                && shipment.LicenseId == order.LicenseId
                && shipment.Status != ShipmentStatus.Shipped));

    /// <summary>
    /// Lisansta kişinin (<paramref name="customerIds"/>: asıl ve kopya kayıtlarının "N" biçimli kimlikleri) siparişleri
    /// arasından <see cref="IsEligible"/>'ın yayın devri DIŞINDAKİ koşullarını SQL'de geçenler: iptal edilmemiş, kargo
    /// ücreti ve geçici yedek değil, bir yayına bağlı, aynı lisansta Shipped dosyaya bağlı değil. Yayının devri ayrıca
    /// süzülür: devredilmiş olanlar iptal edilebilir, devredilmemiş olanlar canlı yayındadır (masaüstünden iptal edilir).
    /// İzlemeyi ve sırayı çağıran seçer. Devredilmiş yayının satırlarında bu kural <see cref="IsEligible"/> ile eşdeğer
    /// kalmalı: kartın okuması en çok <see cref="MaxOrders"/> + 1 adayı burada alıp <see cref="IsEligible"/> ile yeniden
    /// süzer; yalnız <see cref="IsEligible"/>'a eklenen bir koşul listeyi sessizce kısaltır ve kırpılmayı gizler.
    /// </summary>
    public static IQueryable<Order> Candidates(
        LicenseDbContext db, Guid licenseId, IReadOnlyCollection<string> customerIds) =>
        db.Orders.Where(o =>
            o.LicenseId == licenseId
            && customerIds.Contains(o.CustomerId)
            && o.CancelledAt == null
            && !o.IsShippingFee
            && !o.IsTentativeBackup
            && o.SessionId != null
            && (o.ShipmentId == null
                || !db.Shipments.Any(s =>
                    s.LicenseId == licenseId && s.Id == o.ShipmentId && s.Status == ShipmentStatus.Shipped)));
}
