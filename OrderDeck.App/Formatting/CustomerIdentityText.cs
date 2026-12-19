using OrderDeck.Core.Customers;

namespace OrderDeck.App.Formatting;

/// <summary>
/// Müşteri satırının kimlik metinleri — tek tanım. Müşteri kartının kimlik rozeti ("Instagram: kullanici")
/// ve Ayır onayının hesap satırı ("Instagram @kullanici: 70,00 TL", ortak bakiye spec 2026-10-11 §6.1-e)
/// aynı platform adını ve aynı tanıtıcıyı gösterir. <c>CustomerDetailViewModel</c>'den taşındı.
/// </summary>
public static class CustomerIdentityText
{
    /// <summary>Platform kodunu okunabilir etikete çevirir (instagram → Instagram).</summary>
    public static string PlatformLabel(string? platform) => platform?.ToLowerInvariant() switch
    {
        "instagram" => "Instagram",
        "youtube" => "YouTube",
        "facebook" => "Facebook",
        "tiktok" => "TikTok",
        "twitch" => "Twitch",
        _ => string.IsNullOrWhiteSpace(platform) ? "—" : platform,
    };

    /// <summary>
    /// Kimlikte gösterilecek kullanıcı adı. Kayıt formundan gelen müşterilerde <c>DisplayName</c>'e
    /// Ad Soyad yazılıyor (arama listesinde isim görünsün diye), o yüzden <c>Display</c> kullanılamaz —
    /// "Instagram: Ayşe Önal" gibi, handle'ı hiç göstermeyen bir satır çıkar. YouTube'un sohbet satırı
    /// istisna: orada <c>Username</c> = channelId, okunabilir @handle <c>DisplayName</c>'de durur. Kural
    /// platforma değil kullanıcı adının kalıbına bakar (<see cref="CustomerIdentity.HandleOf"/>): formdan
    /// açılan YouTube satırında kullanıcı adı zaten handle'dır ve o gösterilir.
    /// </summary>
    public static string Handle(Customer customer)
        => CustomerIdentity.HandleOf(customer.Platform, customer.Username, customer.DisplayName, customer.FullName);

    /// <summary>
    /// "@"lı tanıtıcı (Ayır onayının hesap satırı). "@" yalnız eksikse eklenir (<c>@@ad</c> olmaz) ve yalnız metin
    /// gerçekten bir tanıtıcıysa: kanal kimlikli müşterinin handle'ı bilinmiyorsa basılan şey Ad Soyad ya da yer
    /// tutucudur, başına "@" gelmez.
    /// </summary>
    public static string AtHandle(Customer customer)
    {
        var handle = Handle(customer);
        if (handle.StartsWith('@')) return handle;
        var handleUnknown = CustomerIdentity.IsYouTubeChannelId(customer.Platform, customer.Username)
                            && string.IsNullOrWhiteSpace(customer.DisplayName);
        return handleUnknown ? handle : "@" + handle;
    }

    /// <summary>
    /// Sunucunun gönderdiği gösterim adı için savunma (banka DTO'larının <c>username</c> alanı). Ortak sözleşmeye
    /// göre sunucu bu alana handle'ı yazar; eski sunucu ham kullanıcı adını gönderir ve YouTube'da bu kanal
    /// kimliğidir. Kalıba uyan değer gelirse kimlik yerine yer tutucu (<c>YouTube …XXXX</c>) döner; öbür her değer
    /// aynen. Null (silinmiş müşteri) null kalır: o davranış çağıranındır.
    /// </summary>
    public static string? ServerHandle(string? platform, string? username)
        => username is null ? null : CustomerIdentity.HandleOf(platform, username, displayName: null);
}
