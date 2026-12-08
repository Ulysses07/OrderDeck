using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.Bank.Shipping;

/// <summary>
/// Bir siparişin kargo bağı için sınıfı (<see cref="ShippingOrderFilter.Classify"/>; S3d planı Karar 10). İlk ikisi siparişi
/// bağlanabilir sayar (<see cref="Live"/> devirde); öbürleri düşme nedenidir. Sipariş yoksa <see cref="Missing"/>; birden çok neden
/// tutarsa bu sıradaki ilki döner.
/// </summary>
public enum ShippingOrderVerdict
{
    /// <summary>Bağlanabilir: bağsız, iptal edilmemiş, geçici yedek değil, kargo bağı bilinen (<c>OriginReplicaId</c> dolu), yayını
    /// bu lisansta ve devredilmiş, müşterisinin asıl kaydı beklenen kümede. Kargo ücreti satırı dahil.</summary>
    Bindable,

    /// <summary><see cref="Bindable"/>'ın öbür koşulları tutar, yayın canlı ya da devrediliyor (<c>ReleasedAt</c> boş): bağ devirde
    /// kurulur (§4.6.1-5, <c>SessionLive</c>); kartta <c>live</c> işaretiyle gelir, sürümü istenmez (H4).</summary>
    Live,

    /// <summary>İptal edilmiş (<c>CancelledAt</c> dolu). Öteki nedenlerden önce gelir: onaydan sonraki iptal, sipariş başka dosyaya
    /// bağlı ya da kişiden çıkmış olsa da görünmeden geçmesin (§4.6.1-5).</summary>
    Cancelled,

    /// <summary>Bir kargo dosyasına bağlı (<c>ShipmentId</c> dolu): başka bir yol ("Elle gir", komut, başka adım) bağlamış.</summary>
    BoundElsewhere,

    /// <summary>Geçici yedek (<c>IsTentativeBackup</c>): onaylanmamış yedek kargoya girmez.</summary>
    Backup,

    /// <summary>Kargo bağı ya da yayını bilinmiyor: <c>OriginReplicaId</c> boş (M22), <c>SessionId</c> boş ya da yayını bu lisansta
    /// bulunmadı.</summary>
    UnknownOrigin,

    /// <summary>Müşterisinin asıl kaydı beklenen kümede değil: başka müşterinin ya da kişiden çıkmış.</summary>
    OtherCustomer,

    /// <summary>Sipariş bulunamadı (silinmiş).</summary>
    Missing,
}

/// <summary>
/// Kargo bağının tek sipariş süzgeci (banka havalesi spec'i 2026-10-10 §4.6.2 Aday (H3) ve Doğrulama (H4), §4.6.1-4/5; S3d planı
/// Görev 3, Karar 10). Koşucu, <c>candidates</c> ve <c>decide</c> bir siparişin bağlanıp bağlanamayacağını buradan okur: ayrı
/// yazılan süzgeç ayrışırdı. Saf yüklemdir, veritabanı ve saat okumaz: siparişi (Id'den ya da kişi üyeliğiyle), yayınını ve
/// müşterisinin asıl kaydını çağıran yükler. Müşteri asıl kayıttan sınanır: kopya Id'siyle saklanmış donmuş sipariş düşmez.
///
/// <para><b>H3/H4.</b> Aday kişinin asıl kayıtlarının bağsız, iptalsiz, geçici yedek olmayan, <c>OriginReplicaId</c> ve
/// <c>SessionId</c> dolu siparişidir; kargo ücreti satırı da (kart onu listeler, bugünkü <c>attach-shipment</c> onu da bağlar).
/// Devredilmemiş yayının siparişi dışlanmaz, <see cref="ShippingOrderVerdict.Live"/> gelir: <c>decide</c>'ın doğrulaması canlı
/// siparişte yalnız üyeliğe ve bağsızlığa bakar, sürüm istemez; bağı devirde koşucu bu süzgeçle kurar.</para>
///
/// <para><b>Çağıranın kendi yayını yok.</b> <c>attach-shipment</c>'ın SQL süzgeci
/// (<see cref="SalesCommandScope.LoadAttachCandidatesAsync"/>) çağıran kopyanın kendi canlı yayınını da aday sayar; bu süzgeç
/// saymaz: koşucunun kopyası <see cref="Guid.Empty"/>'dir, <c>candidates</c> ve <c>decide</c> çağıran kopyayı taşımaz (§6
/// gövdesinde <c>replicaId</c> yok). Yayını açan PC'nin kendi devredilmemiş yayını da <c>Live</c> gelir, bağ devirde kurulur
/// (tasarımdan ayrılır: §4.6.2 Aday, §6 <c>live</c>; yön güvenli, bağ gecikir, yanlış kurulmaz).</para>
///
/// <para><b>SQL süzgeciyle eşdeğerlik.</b> SQL süzgeci değişmez. Aynı müşteri için ve çağıranın kendi yayını yokken siparişin öbür
/// koşulları iki süzgeçte aynıdır; müşteri ise ayrı eşlenir. SQL süzgeci saklanan Id'yi attach'ın çözdüğü asıl kayıtla varsayılan
/// harmanda (CI_AS) karşılaştırır; burada çağıran saklanan Id'yi asıl kayda çözer, süzgeç onu adım anahtarı biçiminde ordinal
/// karşılaştırır (aşağıda Harman). Bağlanabilir küme bu yüzden iki durumda ayrılır: kopya Id'siyle saklanmış sipariş burada
/// bağlanabilir, SQL süzgecinde aday değildir; GUID'siz yerel Id'nin harmanın eşit saydığı ama ordinal olarak farklı yazımı (harf
/// farkı gibi) SQL süzgecinde aday, burada başka müşteridir (kilit adının kuralı, Karar 11). GUID'li Id'nin harf farkı ikisinde de
/// aynı müşteridir. İlişkisel test eşdeğerliği yalnız kendi matrisi için sabitler
/// (<c>SalesCommandsRelationalTests.Suzgecin_baglanabilir_kumesi_attach_adaylariyla_ayni</c>); bu iki durum matriste yoktur.</para>
///
/// <para><b>Harman.</b> Siparişin müşterisi SQL'de adımın müşteri satırıyla karşılaştırılmaz ya da birleştirilmez:
/// <c>PaymentShipmentStep.CustomerKey</c> <c>Latin1_General_100_BIN2</c>, <c>Orders.CustomerId</c> varsayılan harmandadır, doğrudan
/// karşılaştırma 468 (harman çakışması) alır (S2a devri). Değerler sorguya parametreyle girer, eşitlik burada, bellekte ve ordinal:
/// asıl kayıt adımın <c>CustomerKey</c> biçimine getirilir (GUID'li kayıt küçük harf "N", GUID'siz yerel müşteri ham). Adımın
/// anahtarı küçük harftir, <c>CanonicalHexOfAsync</c> ise asıl kaydı saklandığı harfle döndürür; kilit adının kuralı da budur
/// (<see cref="SalesCommandLock.ShipmentResource"/>, Karar 11).</para>
/// </summary>
public static class ShippingOrderFilter
{
    /// <summary>
    /// Siparişin sınıfı (sınıf özeti): sipariş yoksa <see cref="ShippingOrderVerdict.Missing"/>; yoksa sırayla iptal, başka dosyaya
    /// bağ, geçici yedek, bilinmeyen kaynak ya da yayın, kümede olmayan müşteri; hiçbiri tutmazsa yayın devredilmişse
    /// <see cref="ShippingOrderVerdict.Bindable"/>, değilse <see cref="ShippingOrderVerdict.Live"/>.
    /// </summary>
    /// <param name="order">Sipariş; bulunmadıysa (silinmiş) null.</param>
    /// <param name="session">Siparişin yayını, bu lisanstan; <c>SessionId</c> boşsa ya da yayın bulunmadıysa null. Başka yayının ya da
    /// başka lisansın satırı bilinmeyen yayın sayılır.</param>
    /// <param name="canonicalCustomer">Siparişin müşterisinin asıl kaydı (<c>CustomerIdResolver.CanonicalHexOfAsync</c>; harfi
    /// saklandığı gibi olabilir); bilinmiyorsa null.</param>
    /// <param name="customers">Beklenen asıl kayıtlar, adımın <c>CustomerKey</c> biçiminde (GUID'li kayıt küçük harf "N", GUID'siz
    /// ham), ordinal karşılaştırıcıyla: koşucuda adımın müşteri satırı, <c>candidates</c> ve <c>decide</c>'da kişinin asıl kayıtları.</param>
    public static ShippingOrderVerdict Classify(
        Order? order, StreamSession? session, string? canonicalCustomer, IReadOnlySet<string> customers)
    {
        ArgumentNullException.ThrowIfNull(customers);
        if (order is null) return ShippingOrderVerdict.Missing;
        if (order.CancelledAt is not null) return ShippingOrderVerdict.Cancelled;
        if (order.ShipmentId is not null) return ShippingOrderVerdict.BoundElsewhere;
        if (order.IsTentativeBackup) return ShippingOrderVerdict.Backup;
        if (order.OriginReplicaId is null || session is null || order.SessionId != session.Id
            || session.LicenseId != order.LicenseId)
            return ShippingOrderVerdict.UnknownOrigin;
        if (canonicalCustomer is null || !customers.Contains(KeyOf(canonicalCustomer)))
            return ShippingOrderVerdict.OtherCustomer;
        return session.ReleasedAt is not null ? ShippingOrderVerdict.Bindable : ShippingOrderVerdict.Live;
    }

    /// <summary>Asıl kaydın adım anahtarı biçimi: GUID'li ("N") kayıt küçük harf "N", GUID'siz yerel müşteri ham
    /// (<c>PaymentShipmentSteps</c>'in <c>CustomerKey</c> kuralı).</summary>
    private static string KeyOf(string canonicalCustomer) =>
        PaymentPersonKey.TryParseGuid(canonicalCustomer, out var id) ? id.ToString("N") : canonicalCustomer;
}
