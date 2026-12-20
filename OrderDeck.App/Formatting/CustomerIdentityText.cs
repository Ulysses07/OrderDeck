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
    /// "Instagram: Ayşe Önal" gibi, handle'ı hiç göstermeyen bir satır çıkar. YouTube istisna: orada
    /// <c>Username</c> = channelId, okunabilir @handle <c>DisplayName</c>'de durur.
    ///
    /// <para>Kanal kimlikli YouTube satırında ortak kural çalışır (<see cref="CustomerIdentity.HandleOf"/>:
    /// handle, yoksa Ad Soyad, yoksa yer tutucu — kimliğin kendisi hiçbir zaman). Öbür bütün satırlarda sonuç
    /// bu kuraldan önceki hâliyle aynıdır: YouTube'da gösterilen ad, öbür platformlarda kullanıcı adı.</para>
    /// </summary>
    public static string Handle(Customer customer)
        => CustomerIdentity.IsYouTubeChannelId(customer.Platform, customer.Username)
            ? CustomerIdentity.HandleOf(customer.Platform, customer.Username, customer.DisplayName, customer.FullName)
            : customer.Platform?.ToLowerInvariant() == "youtube" ? customer.Display : customer.Username;

    /// <summary>
    /// "@"lı tanıtıcı (Ayır onayının hesap satırı): "@" yalnız eksikse eklenir (<c>@@ad</c> olmaz). Tek istisna:
    /// kanal kimlikli müşterinin handle'ı bilinmiyorsa basılan şey Ad Soyad ya da yer tutucudur, tanıtıcı değil —
    /// başına "@" gelmez. Öbür bütün satırlarda eskisi gibi.
    /// </summary>
    public static string AtHandle(Customer customer)
    {
        var handle = Handle(customer);
        if (handle.StartsWith('@')) return handle;
        var handleUnknown = CustomerIdentity.IsYouTubeChannelId(customer.Platform, customer.Username)
                            && !CustomerIdentity.HasShownName(customer.Platform, customer.DisplayName);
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
