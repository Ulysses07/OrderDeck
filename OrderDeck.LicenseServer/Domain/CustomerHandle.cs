namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// Müşterinin İNSANA gösterilen tanıtıcısı (handle) — tek tanım. YouTube müşterisinin kalıcı kimliği kanal kimliğidir
/// (<c>Username = "UC…"</c>, 24 karakter); okunabilir ad (<c>@handle</c>) <c>DisplayName</c>'de durur. Kanal kimliği saklanır
/// ve kimlik olarak kullanılmaya devam eder (eşleştirme anahtarı, tekil indeks, senkron protokolü); sahibe ise her yerde
/// handle gösterilir. Masaüstü ve panel aynı kuralı uygular (ortak sözleşme 2026-12-19): üç kod tabanında aynı dört basamak.
///
/// <para><b>Yalnız gösterim.</b> Çıktı hiçbir zaman kimlik değildir: arama anahtarı, sıra anahtarı ya da bir sonraki isteğin
/// parametresi olarak <see cref="WpfCustomerProjection.Username"/> / <see cref="WpfCustomerProjection.IdentityKey"/> kullanılır.
/// Sorgu içinde çağrılmaz (EF çeviremez): satırlar okunduktan sonra bellekte uygulanır.</para>
///
/// <para><b>Silinmiş müşteri.</b> Kullanıcı adı gösterilmeyen satırda (KVKK silmesi: "(silinmiş müşteri)" ya da null) kural
/// çağrılmaz; o davranış çağıranındır ve değişmez.</para>
/// </summary>
public static class CustomerHandle
{
    /// <summary>Kanal kimliğinin uzunluğu: <c>UC</c> + 22 karakter.</summary>
    public const int ChannelIdLength = 24;

    /// <summary>Kanal kimliğinin okunabilir adı yokken basılan etiketin öneki: ardından kimliğin son
    /// <see cref="FallbackTailLength"/> karakteri gelir (<c>YouTube …a1B2</c>).</summary>
    public const string FallbackPrefix = "YouTube …";

    /// <summary>Okunabilir adı olmayan kanal kimliğinden etikete giren son karakter sayısı.</summary>
    public const int FallbackTailLength = 4;

    /// <summary>
    /// Kullanıcı adı bir YouTube kanal kimliği mi: <c>^UC[A-Za-z0-9_-]{22}$</c> kalıbına birebir uyuyor (kırpılmaz, büyük-küçük
    /// harf duyarlı) VE platform <c>youtube</c> (kırpılmış, harf duyarsız) ya da bilinmiyor (null, boş, yalnız boşluk).
    /// Başka platformun <c>UC…</c> biçimli kullanıcı adı kanal kimliği sayılmaz: orada kullanıcı adı zaten okunabilir addır.
    /// </summary>
    public static bool IsYouTubeChannelId(string? platform, string? username)
    {
        if (!MatchesChannelIdPattern(username)) return false;
        var trimmed = platform?.Trim();
        return string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, "youtube", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Bir AD (görünen ad, Ad Soyad) kanal kimliği biçiminde mi: KIRPILMIŞ hâli <c>^UC[A-Za-z0-9_-]{22}$</c> kalıbına uyuyor
    /// (<c>" UC… "</c> de kimlik biçimindedir; sözleşmenin Ek 2'si). Platforma bakmaz. Kalıbın ad tarafındaki tek tanımı:
    /// adı gösteren ya da ada göre arayan her yer bunu (ya da <see cref="ReadableName"/>'i) çağırır, kalıbı kopyalamaz.
    /// </summary>
    public static bool IsChannelIdShaped(string? value) => value is not null && MatchesChannelIdPattern(value.Trim());

    /// <summary>
    /// Kanal kimlikli satırda gösterilebilecek ad: boşsa (null, boş, yalnız boşluk) ya da kanal kimliği biçimindeyse
    /// (<see cref="IsChannelIdShaped"/>) null, değilse aynen. <see cref="For"/>'un 2. ve 3. basamağının süzgeci; kanal kimlikli
    /// satırın adını tele yazan ya da adıyla arayan yer de aynısını kullanır (kimlik ad yolundan da basılmaz, eşleşmez).
    /// </summary>
    public static string? ReadableName(string? value) =>
        string.IsNullOrWhiteSpace(value) || IsChannelIdShaped(value) ? null : value;

    /// <summary>Değer <c>^UC[A-Za-z0-9_-]{22}$</c> kalıbına birebir uyuyor mu (kırpmadan, platforma bakmadan).</summary>
    private static bool MatchesChannelIdPattern(string? value)
    {
        if (value is null || value.Length != ChannelIdLength) return false;
        if (value[0] != 'U' || value[1] != 'C') return false;
        for (var i = 2; i < value.Length; i++)
        {
            var c = value[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-')) return false;
        }
        return true;
    }

    /// <summary>
    /// Gösterilecek tanıtıcı, dört basamak:
    /// <list type="number">
    ///   <item>Kullanıcı adı kanal kimliği değilse (<see cref="IsYouTubeChannelId"/>) kullanıcı adı aynen: öbür platformlar ve
    ///   kanal kimliğiyle kayıtlı olmayan YouTube satırları (orada kullanıcı adı zaten handle'dır, görünen ad Ad Soyad
    ///   olabilir).</item>
    ///   <item>Kanal kimliğiyse ve görünen ad boş değilse (yalnız boşluk boş sayılır) görünen ad aynen: başındaki <c>@</c>
    ///   korunur, eklenmez, silinmez. Görünen adın kendisi kanal kimliği biçimindeyse (<see cref="IsChannelIdShaped"/>, kırpılmış
    ///   hâliyle) BOŞ sayılır ve sonraki basamağa düşülür (sözleşmenin eki): kimlik bu yoldan da basılmaz.</item>
    ///   <item>Görünen ad boşsa ve Ad Soyad biliniyorsa Ad Soyad. Ad Soyad da kimlik biçimindeyse boş sayılır (Ek 2).</item>
    ///   <item>Hiçbiri yoksa <c>YouTube …XXXX</c> (kanal kimliğinin son dört karakteri). Kanal kimliğinin tamamı hiçbir zaman
    ///   ana metin olarak basılmaz.</item>
    /// </list>
    /// </summary>
    /// <param name="platform">Müşterinin platformu; bilinmiyorsa null (kalıba uyan kullanıcı adı yine kanal kimliği sayılır).</param>
    /// <param name="username">Saklanan kullanıcı adı (kimlik). Null olamaz: silinmiş müşteride kural çağrılmaz.</param>
    /// <param name="displayName">Platform takma adı (sohbetteki ad).</param>
    /// <param name="fullName">Ad Soyad; çağıranın elinde yoksa (ör. sipariş satırı) verilmez.</param>
    public static string For(string? platform, string username, string? displayName, string? fullName = null)
    {
        ArgumentNullException.ThrowIfNull(username);
        if (!IsYouTubeChannelId(platform, username)) return username;
        return ReadableName(displayName) ?? ReadableName(fullName) ?? FallbackPrefix + username[^FallbackTailLength..];
    }
}
