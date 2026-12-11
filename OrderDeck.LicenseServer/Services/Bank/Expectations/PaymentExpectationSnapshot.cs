using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Bank.Expectations;

// Beklenti çekirdeğinin (PaymentExpectationMath) girdisi: okuyucunun veritabanından okuyup doldurduğu, veritabanından bağımsız
// anlık görüntü (banka havalesi spec'i 2026-10-10 §2.1, §4.6.1-2). Çekirdek saf kalır; görüntüyü okuyucu kurar (S3a planı
// Görev 6). S3d ayrı görüntü kurmadı: kargo adımı okuyucudan okur, adım satırlarını bindirmeyle (ExpectationStepOverlay) verir;
// ShortageTracker yazımın tahsis farkını çekirdeğin Remaining'ine ekler; devirde yeniden sormanın ücret tavanı (CeilingsAsync)
// etkin tutarın üst sınırını kendisi kurar ve Remaining'e etkin tutar yerine onu verir. Tahsis kuralının birimi (AllocationUnit,
// §4.2) bu görüntüden kurulur (S3b planı Görev 6).

/// <summary>
/// Bir ödeme isteği kaydı (<see cref="PaymentRequestRecord"/>), yani beklenti (spec §2.1).
/// </summary>
/// <param name="Id">Kayıt; tahsislerin <c>ExpectationId</c>'si.</param>
/// <param name="Version">Kaydın jetonu (<see cref="PaymentRequestRecord.Version"/>).</param>
/// <param name="Kind">Kira ya da kirasız kayıt.</param>
/// <param name="State">Etkin hâl: süresi dolmuş <c>Sending</c> kira <c>Unconfirmed</c>'dır
/// (<c>PaymentRequestRules.IsExpiredLease</c>), satırı yazılmamış olsa da.</param>
/// <param name="ScopeKey">Kapsam (<c>session:{id}</c>, <c>cumulative</c>, <c>legacy</c>, <c>legacy:{anahtar}</c>).</param>
/// <param name="StartedAt">İstek anı: "en yeni", "en eski" ve süre buna göredir, <paramref name="FinishedAt"/>'e göre değil
/// (§2.1).</param>
/// <param name="FinishedAt">Kaydın kapandığı an (sunucunun alış anı).</param>
/// <param name="LeaseUntil">Kiranın dolduğu an.</param>
/// <param name="ProductTotal">İstekteki ürün toplamı; kirasız kayıtta boş.</param>
/// <param name="TotalBeforeBalance">Kargo dahil, bakiyeden önceki tutar; kirasız kayıtta boş.</param>
/// <param name="NetAmount">İstenen net tutar; <c>finish</c>'siz kirada boş.</param>
/// <param name="ShippingThresholdAtRequest">İstekteki ücretsiz kargo eşiği; boş: S3a öncesi kira, kirasız kayıt, geri alma
/// penceresi ya da kargo kapalıydı.</param>
/// <param name="ShippingFeeAtRequest">İstekteki kargo ücreti ayarı (hesaplanan ücret değil).</param>
/// <param name="RecipientPaysAtRequest">İstekteki alıcı-öder değeri.</param>
/// <param name="Orders">İsteğin siparişleri (<c>RecordOrders</c>): kümesi istekte donar, sonra eklenen sipariş girmez.</param>
/// <param name="MembersOutsidePerson">Kaydın bir üyesi bugün kişinin dışında (Ayır; iki kişiye kesişen kayıt, §2.1).</param>
public sealed record ExpectationRecord(
    Guid Id,
    int Version,
    PaymentRequestKind Kind,
    PaymentRequestState State,
    string ScopeKey,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    DateTimeOffset? LeaseUntil,
    decimal? ProductTotal,
    decimal? TotalBeforeBalance,
    decimal? NetAmount,
    decimal? ShippingThresholdAtRequest,
    decimal? ShippingFeeAtRequest,
    bool? RecipientPaysAtRequest,
    IReadOnlyList<ExpectationRecordOrder> Orders,
    bool MembersOutsidePerson);

/// <summary>İsteğin bir siparişi (<see cref="PaymentRequestRecordOrder"/>).</summary>
/// <param name="OrderId">Sipariş.</param>
/// <param name="PriceAtRequest">İstek anındaki fiyat; boş: S3a öncesi kira, kirasız kayıt ya da geri alma penceresi.</param>
public sealed record ExpectationRecordOrder(Guid OrderId, decimal? PriceAtRequest);

/// <summary>Siparişin okuma anındaki hâli (<see cref="Order"/>).</summary>
/// <param name="Id">Sipariş.</param>
/// <param name="Price">Güncel fiyat.</param>
/// <param name="Contributes">Hâlâ toplama giriyor: <c>LabelRules.Contribution</c> (basılmış, iptal edilmemiş, geçici yedek
/// değil), kişiden bağımsız (S3a planı Karar 8d).</param>
/// <param name="InPerson">Siparişin müşterisi bugün kişide: üyelik değişimi (gruplama, birleştirme, Ayır) bunu düşürür.</param>
/// <param name="CancelledAt">İptal anı; doluysa sipariş iptal edilmiştir.</param>
/// <param name="CancelSetAt">İptalin sunucu damgası; damgasız iptal tahsisten "sonra" sayılır (Karar 8f).</param>
/// <param name="ShipmentId">Kargo bağı.</param>
/// <param name="ShipmentSetAt">Kargo bağının sunucu damgası; damgasız bağ tahsissiz sayılır (§2.1).</param>
public sealed record ExpectationOrder(
    Guid Id,
    decimal Price,
    bool Contributes,
    bool InPerson,
    DateTimeOffset? CancelledAt,
    DateTimeOffset? CancelSetAt,
    Guid? ShipmentId,
    DateTimeOffset? ShipmentSetAt);

/// <summary>Beklentinin bir tahsisi (<see cref="PaymentExpectationAllocation"/>, §2.2).</summary>
/// <param name="ExpectationId">Kapatılan kayıt.</param>
/// <param name="Kind">Parası gelmiş (<c>Payment</c>, <c>OffBank</c>) ya da ödemesiz kapanış (<c>Waived</c>,
/// <c>Cancelled</c>).</param>
/// <param name="Amount">Tutar.</param>
/// <param name="CreatedAt">Yazıldığı an.</param>
/// <param name="ReversedAt">Geri alındığı an; doluysa sayılmaz.</param>
public sealed record ExpectationAllocation(
    Guid ExpectationId,
    PaymentAllocationKind Kind,
    decimal Amount,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReversedAt);

/// <summary>Kargo adımının donmuş ya da kart seçimiyle yazılmış siparişi (<see cref="PaymentShipmentStepOrder"/>,
/// §4.6.3).</summary>
/// <param name="OrderId">Sipariş.</param>
/// <param name="RecordId">Adımın seçtiği kayıt; boş: kart seçimi (S3d'nin <c>decide</c>'ı, seçimdeki kayıtların hiçbiri
/// siparişi içermiyorsa boş yazar).</param>
/// <param name="PriceAtApproval">Onay (ya da kartta karar) anındaki fiyat.</param>
/// <param name="BoundShipmentId">Adımın kurduğu kargo bağı.</param>
/// <param name="BoundSetAt">Adımın kurduğu bağın damgası.</param>
/// <param name="StepLive">Adım <c>Reverting</c> ya da <c>Closed</c> değil: onayı geri alınmamış.</param>
public sealed record ExpectationStepOrder(
    Guid OrderId,
    Guid? RecordId,
    decimal PriceAtApproval,
    Guid? BoundShipmentId,
    DateTimeOffset? BoundSetAt,
    bool StepLive);

/// <summary>
/// Tahsis kuralının birimi (<see cref="PaymentExpectationMath.AllocateConfirm"/>,
/// <see cref="PaymentExpectationMath.AllocateReceipt"/>; spec §4.2, §2.2, S3b planı Karar 8-9): kişi×kapsam, Birleştir/Ayır
/// kapsamında (§2.1) kayıt. Kalan birimindir, tahsis temsilcisine yazılır.
/// </summary>
/// <param name="Key">Birimin anahtarı: kişi×kapsamda yayının Guid'iyle normalleştirilmiş kapsam, Birleştir/Ayır kapsamında kayıt.
/// Kural okumaz; yazıcı kayıt jetonlarını onunla eşler.</param>
/// <param name="Representative">Tahsisin yazıldığı kayıt (tahsisin <c>ExpectationId</c>'si); birimi kuran seçer ("Evet"te
/// seçilenlerin istek anına göre en yenisi, S3b planı Karar 8).</param>
/// <param name="RequestedAt">Birimin istek anı: kural birimleri buna, eşitlikte <paramref name="Representative"/>'e göre sıralar
/// (en eskiden; okuyucunun sırası).</param>
/// <param name="Remaining">Birimin kalanı (<see cref="PaymentExpectationMath.Remaining"/>): kişi×kapsamda kapsamın, Birleştir/Ayır
/// kapsamında kaydın. Boş: etkin tutar bilinmiyor, birim tahsis almaz.</param>
/// <param name="NetAmount">İstenen net tutar: küçülme payının tavanı (küçülmeden önceki kalan
/// <c>NetAmount − Paid</c>).</param>
/// <param name="Paid">Birimin geri alınmamış, parası gelmiş tahsisleri (<c>Payment</c> + <c>OffBank</c>). Ödemesiz kapanış
/// (<c>Waived</c>, <c>Cancelled</c>) sayılmaz; küçülme payının onları sayıp saymayacağı S5'te.</param>
/// <param name="Shrunk">Küçülmüş: etkin tutar <paramref name="NetAmount"/>'tan küçük (§4.2, §4.6.1-2). Küçülme payını yalnız
/// küçülmüş birim alır.</param>
public sealed record AllocationUnit(
    string Key,
    Guid Representative,
    DateTimeOffset RequestedAt,
    decimal? Remaining,
    decimal? NetAmount,
    decimal Paid,
    bool Shrunk);
