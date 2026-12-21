using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.CustomerSync;

/// <summary>
/// Müşteri satırının ekranda gösterilecek tanıtıcısı (spec 2026-12-21 §5, plan "Hesap metni"). Panel müşteri listesi ve
/// kartının kuralı (<see cref="HandleOf"/>, eskiden <c>PanelCustomersController</c>'daydı) ile kişi satırlarının
/// (iade seçeneği, iptal satırı, kargo dosyası dökümü) silinmiş üye kuralı (<see cref="HandleOrPurged"/>) tek yerde.
/// Ham <c>"@" + Username</c> yazılmaz.
/// </summary>
public static class CustomerIdentity
{
    /// <summary>KVKK ile silinmiş üyenin satırında gösterilen metin. Siparişteki ad bile taşınmaz.</summary>
    public const string PurgedText = "(silinmiş hesap)";

    /// <summary>
    /// Gösterilecek tanıtıcı: <see cref="CustomerHandle.For"/>, görünen ad olarak asıl kaydınki
    /// (<paramref name="canonicalDisplayName"/>), o boşsa ya da kanal kimliği biçimindeyse (<see cref="CustomerHandle.ReadableName"/>)
    /// yanıtta gösterilen (<paramref name="shownDisplayName"/>: sipariş satırının takma adı; siparişsiz müşteride ad soyada düşmüş
    /// olabilir, o zaman kuralın Ad Soyad basamağıyla aynı sonuç). Kullanıcı adı yoksa (kimliği okunamayan satır) null.
    /// </summary>
    public static string? HandleOf(string platform, string username, string? shownDisplayName,
        string? canonicalDisplayName, string? fullName)
        => string.IsNullOrEmpty(username)
            ? null
            : CustomerHandle.For(platform, username,
                CustomerHandle.ReadableName(canonicalDisplayName) ?? shownDisplayName, fullName);

    /// <summary>
    /// Kişi satırının tanıtıcısı: silinmiş üyede <see cref="HandleOf"/> hiç çağrılmaz, <see cref="PurgedText"/> döner
    /// (sunucu silmede <c>Username</c>'i tutar, <c>WpfCustomerProjection.ScrubPersonal</c>; kimlik alanları taşınmaz).
    /// Canlı üyede <see cref="HandleOf"/>.
    /// </summary>
    public static string? HandleOrPurged(bool purged, string platform, string username, string? shownDisplayName,
        string? canonicalDisplayName, string? fullName)
        => purged ? PurgedText : HandleOf(platform, username, shownDisplayName, canonicalDisplayName, fullName);
}
