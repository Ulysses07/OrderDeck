using OrderDeck.Core.Customers;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Storage.Repositories;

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
    ///
    /// <para>Bekleyen yönlendirmeli kopyanın emekli yerel adı (göç 055) özgün adıyla basılır
    /// (<see cref="CustomerIdentity.UnretiredUsernameOf"/>); "@"lı yazım ve hesap metinleri de.</para>
    /// </summary>
    public static string Handle(Customer customer)
        => Handle(customer.Platform, CustomerIdentity.UnretiredUsernameOf(customer.Username, customer.Id), customer.DisplayName,
            customer.FullName);

    private static string Handle(string? platform, string? username, string? displayName, string? fullName)
        => CustomerIdentity.IsYouTubeChannelId(platform, username)
            ? CustomerIdentity.HandleOf(platform, username, displayName, fullName)
            : platform?.ToLowerInvariant() == "youtube"
                ? CustomerIdentity.NameOf(platform, username, displayName, fullName)
                : username ?? string.Empty;

    /// <summary>
    /// "@"lı tanıtıcı (Ayır onayının hesap satırı): "@" yalnız eksikse eklenir (<c>@@ad</c> olmaz). Tek istisna:
    /// kanal kimlikli müşterinin handle'ı bilinmiyorsa basılan şey Ad Soyad ya da yer tutucudur, tanıtıcı değil —
    /// başına "@" gelmez. Öbür bütün satırlarda eskisi gibi.
    /// </summary>
    public static string AtHandle(Customer customer)
        => AtHandle(customer.Platform, CustomerIdentity.UnretiredUsernameOf(customer.Username, customer.Id), customer.DisplayName,
            customer.FullName);

    private static string AtHandle(string? platform, string? username, string? displayName, string? fullName)
    {
        var handle = Handle(platform, username, displayName, fullName);
        if (handle.StartsWith('@')) return handle;
        var handleUnknown = CustomerIdentity.IsYouTubeChannelId(platform, username)
                            && !CustomerIdentity.HasShownName(platform, displayName);
        return handleUnknown ? handle : "@" + handle;
    }

    /// <summary>Silinmiş (KVKK) hesabın hesap metni: ad ve kullanıcı adı yazılmaz.</summary>
    public const string PurgedAccountText = "(silinmiş hesap)";

    /// <summary>Müşteri satırı yerelde henüz olmayan hesabın metni (mod On'da akış müşteri çekişinden önde olabilir).</summary>
    public const string UnknownAccountText = "(bilinmeyen hesap)";

    /// <summary>
    /// Kargo havuzundaki hesabın metni (spec 2026-12-21 §9.2): <see cref="PlatformLabel"/> + " " + <see cref="AtHandle(Customer)"/>
    /// kuralı, ham alanlardan ("Instagram @kullanici"; kanal kimlikli YouTube'da kimlik basılmaz). Silinmiş hesapta
    /// "(silinmiş hesap)", müşteri satırı yoksa "(bilinmeyen hesap)".
    /// </summary>
    public static string AccountText(PoolAccount account)
    {
        if (account.Purged) return PurgedAccountText;
        if (account.Platform is null && account.Username is null) return UnknownAccountText;
        return PlatformLabel(account.Platform) + " "
               + AtHandle(account.Platform, CustomerIdentity.UnretiredUsernameOf(account.Username, account.CustomerId),
                   account.DisplayName, account.FullName);
    }

    /// <summary>
    /// Müşteri kartının etiket satırındaki hesap metni (spec 2026-12-21 §6): <see cref="AccountText(PoolAccount)"/> ile
    /// aynı kural — silinmişte "(silinmiş hesap)", müşteri satırı yerelde yoksa "(bilinmeyen hesap)".
    /// </summary>
    public static string AccountText(CustomerLabelRow row)
        => AccountText(new PoolAccount(row.CustomerId, row.Platform, row.Username, row.DisplayName, row.FullName,
            row.Purged, 0));

    /// <summary>
    /// Yerel müşteri satırının hesap metni (<see cref="AccountText(PoolAccount)"/> kuralı): anahtar asıl kayda çözülür;
    /// silinmişte "(silinmiş hesap)" (ad alanları okunmaz), müşteri satırı yerelde yoksa "(bilinmeyen hesap)". Elle gir
    /// ve banka kargo adımının seçim listesi (spec 2026-12-21 §9.2).
    /// </summary>
    public static string AccountText(CustomerRepository customers, string customerId)
    {
        var person = customers.GetPerson(customerId);
        var member = person.Members.FirstOrDefault(m => string.Equals(m.Id, person.LeasedId, StringComparison.Ordinal));
        if (member is { Purged: true }) return PurgedAccountText;
        return customers.GetById(person.LeasedId) is { } c
            ? AccountText(new PoolAccount(c.Id, c.Platform, c.Username, c.DisplayName, c.FullName, Purged: false, 0))
            : UnknownAccountText;
    }

    /// <summary>
    /// Sunucunun gönderdiği tanıtıcıdan hesap metni (banka adayının <c>Handle</c>'ı, spec 2026-12-21 §9.2): aynı
    /// "Platform @hesap" kuralı; sunucunun "(silinmiş hesap)" metni aynen kalır, kanal kimliği basılmaz
    /// (<see cref="ServerHandle"/>). YouTube'da değer aynen basılır: sunucunun <c>HandleOf</c>'u orada görünen ad,
    /// Ad Soyad ya da yer tutucu döner ve bunlar ayırt edilemez; yerel <see cref="AtHandle(Customer)"/> kuralı da Ad
    /// Soyad ve yer tutucunun başına "@" koymaz. Öbür platformlarda "@" yalnız eksikse eklenir.
    /// </summary>
    public static string ServerAccountText(string? platform, string handle)
    {
        if (handle == PurgedAccountText) return PurgedAccountText;
        var shown = ServerHandle(platform, handle)!;
        var asIs = string.Equals(platform?.Trim(), "youtube", StringComparison.OrdinalIgnoreCase)
                   || shown.StartsWith('@');
        return PlatformLabel(platform) + " " + (asIs ? shown : "@" + shown);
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
