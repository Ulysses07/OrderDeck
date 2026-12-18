namespace OrderDeck.LicenseServer.Services.Push;

/// <summary>
/// Mobile push notification fan-out. Implementations: <see cref="StubNotificationSender"/>
/// (log-only, default in dev/test) ya da gerçek FCM/APNS gönderici (Faz 2'de
/// `FcmNotificationSender` eklenecek — service account JSON env'den okur).
///
/// Sender her zaman fire-and-forget kullanılır (sync hook'ları içinden);
/// transient hata fırlatmamalı, log'la yetinmeli — push başarısız olsa bile
/// sync controller başarılı dönmelidir.
/// </summary>
public interface INotificationSender
{
    /// <summary>
    /// Belirli bir customer'ın panel cihazlarına push gönderir. Alıcılar her gönderimde
    /// <see cref="PanelPushAudience.For"/> ile seçilir (Y19): etkin bağ, sahip her olayı, eleman yalnız geçerli bağla,
    /// olayın iş lisansı hesabınsa ve olayın bölümü (<c>type</c>) açıksa alır. Her iletinin verisine alıcı cihaz
    /// bağından eklenir. Stale token'lar (FCM 404 / APNS BadDeviceToken) sessizce drop edilir.
    /// </summary>
    /// <param name="customerId">Hedef Customer.Id (License sahibinin Guid'i).</param>
    /// <param name="title">Bildirim başlığı (kısa, &lt;= 50 char).</param>
    /// <param name="body">Bildirim gövdesi (&lt;= 200 char).</param>
    /// <param name="data">Olay verisi — <c>type</c> ve <c>licenseId</c> alıcı seçimini belirler, örn.
    /// {"type":"payment","licenseId":"..."}. Alıcı anahtarları buradan alınmaz.</param>
    Task SendToCustomerAsync(
        Guid customerId,
        string title,
        string body,
        IReadOnlyDictionary<string, string>? data = null,
        CancellationToken ct = default);

    /// <summary>
    /// Birden fazla shopper'ın tüm kayıtlı device'larına push gönderir.
    /// Boş liste no-op. Stale token'lar (ShopperPushDevices'ten) sessizce
    /// drop edilir. Customer (yayıncı) push'undan ayrı bir DB tablosu:
    /// shopper'lar Bearer-Shopper auth + ayrı device kayıt akışıyla gelir.
    /// </summary>
    Task SendToShoppersAsync(
        IReadOnlyCollection<Guid> shopperIds,
        string title,
        string body,
        IReadOnlyDictionary<string, string>? data = null,
        CancellationToken ct = default);
}
