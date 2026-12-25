namespace OrderDeck.Core.Customers;

/// <summary>
/// Sunucudaki müşteri kimliğinin yerel aynası. Sunucu kişi başına tek asıl kaydı
/// (LicenseId, platform, IdentityKey) ile tutar; yerel eşleştirme sunucunun "aynı
/// kişi" dediğiyle birebir örtüşmezse ya yerelde iki kişi tek satıra taşınır ya da
/// aynı kişi iki satırda kalıp her gönderimde yeniden yönlendirilir.
/// </summary>
public static class CustomerIdentity
{
    /// <summary>
    /// SUNUCUDAKİ <c>WpfCustomerProjection.IdentityKeyOf</c> İLE BİREBİR AYNI:
    /// kırp, invariant küçült, 'İ'→'i'. Noktasız 'ı' DOKUNULMAZ (sunucu da
    /// dokunmuyor). Metin eşitliği için kullanılan <c>CustomerUnitMerge.SameText</c>
    /// (C3) ile KARIŞTIRMA — o ı→i de yapar. Biri değişirse öbürü de değişmeli.
    /// </summary>
    public static string KeyOf(string username)
        => username.Trim().ToLowerInvariant().Replace('İ', 'i');

    /// <summary>
    /// <c>IdentityKey</c> kolonuna YAZILACAK değer: kullanıcı adı yoksa ya da anahtarı boşsa (boş,
    /// yalnız boşluk) null. Boş anahtar yazılmaz — platformun bütün boş adlı satırlarını tek kişi
    /// sayardı (kimlik araması onları birleştirir, mezar taşı eşleşmesiyle bir KVKK silmesi hepsini
    /// boşaltırdı). Göç 045'in geri doldurmasındaki <c>NULLIF(od_identity_key(Username), '')</c>
    /// ile aynı; kolonu yazan ya da onaran her yol bunu kullanır.
    /// </summary>
    public static string? KeyOrNull(string? username)
    {
        if (username is null) return null;
        var key = KeyOf(username);
        return key.Length == 0 ? null : key;
    }

    /// <summary>
    /// Formdaki platform tanıtıcısının kimlik olarak kullanılan hâli: kırp, baştaki '@'leri at, yine
    /// kırp. Boşsa tanıtıcı kullanılamaz (ör. yalnız "@" yazılmış). Form yolunun hepsi (kişi upsert'ü,
    /// ad backfill'i, form senkronunun "kimliksiz form" kararı) bunu kullanır: servis tanıtıcıyı
    /// geçerli sayıp depo boş sayarsa form depoda reddedilir ve imleci kilitler.
    /// </summary>
    public static string IntakeHandleOf(string? username) => (username ?? "").Trim().TrimStart('@').Trim();

    /// <summary>
    /// Göç 046: göç öncesi (damgasız) bir grubun bilgisayardan bağımsız numarası. <paramref name="anchor"/>
    /// = çapa üyenin "platform|kimlik anahtarı"; numara onun SHA-256'sının ilk 16 baytı, Guid "N"
    /// biçiminde (32 küçük onaltılık hane) — form gruplarının numarası da bu biçimde. Aynı çapa her
    /// bilgisayarda aynı numarayı verir. DEĞİŞTİRİLMEZ: uygulanmış göç yeniden koşmaz, farklı bir
    /// türetme sonradan güncellenen bilgisayarla eskileri ayrıştırır.
    /// </summary>
    public static string LegacyGroupIdOf(string anchor)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("orderdeck-legacy-group|" + anchor));
        return System.Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>
    /// Sohbetten gelen kullanıcı adının saklanan hâli. Instagram/TikTok/Facebook'ta '@' adın parçası
    /// değildir: form (<see cref="IntakeHandleOf"/>) ve eski Instagram eklentisi onu atar, kimlik "@"sız
    /// tutulur. YouTube'a dokunulmaz (sohbet satırının adı kanal kimliği, @tanıtıcı ayrı eşleşir).
    /// "@"tan başka bir şey kalmazsa ad olduğu gibi döner — boş adlı satır açılmaz.
    /// </summary>
    public static string ChatHandleOf(string platform, string username)
    {
        if (!AtIsNotPartOfHandle(platform)) return username;
        var bare = IntakeHandleOf(username);
        return bare.Length == 0 ? username : bare;
    }

    /// <summary>
    /// Aynı tanıtıcının öbür yazımı ("ad" ↔ "@ad"), yoksa null. 2026-08-05'ten 2026-10 sürümüne dek
    /// Instagram resmi API yolu adı "@ad" diye yazdı; o dönemde açılan satırlar "@"lı kaldı. Arama
    /// önce verilen yazımı dener, bulamazsa bunu — böylece eski "@ad" satırı olan müşteri yeni yorumda
    /// ikinci kez bölünmez, form da ona bağlanır. Yalnız sohbet/form yolunun araması kullanır; senkron
    /// kimliği (<see cref="KeyOf"/>) iki yazımı ayrı tutar (sunucuyla aynı).
    /// </summary>
    public static string? AlternateAtSpellingOf(string platform, string username)
    {
        if (!AtIsNotPartOfHandle(platform)) return null;
        var bare = IntakeHandleOf(username);
        if (bare.Length == 0) return null;
        return username.TrimStart().StartsWith('@') ? bare : "@" + bare;
    }

    private static bool AtIsNotPartOfHandle(string platform)
        => platform.Equals("instagram", System.StringComparison.OrdinalIgnoreCase)
           || platform.Equals("tiktok", System.StringComparison.OrdinalIgnoreCase)
           || platform.Equals("facebook", System.StringComparison.OrdinalIgnoreCase);

    // ── Emekli yerel kimlik (göç 055, bütün dal düzeltmesi madde 30) ──────────────────────────
    // Bekleyen yönlendirmeli kopyanın yerel kullanıcı adı "<ad>#<Id>" olur (CustomerSyncRepository.UpsertPending): tekil
    // indekse çarpmaz, gelen hiçbir adla, anahtarla ya da mezar taşıyla eşleşmez. Bu ad YALNIZ yerel bir işarettir: cihazdan
    // çıkmaz, insana basılmaz. Gönderim (CustomerSyncRepository.GetForPush), KVKK kararının YouTube tanıtıcı köprüsü
    // (CustomerRepository.RecordPurge) ve gösterim özgün adı kullanır (UnretiredUsernameOf). Kimlik olarak kullanılan Username
    // alanı emekli adını taşımayı sürdürür: yerel eşleşme ve arama (ör. yayın raporundan karta gidiş) satırın kendisini bulur.

    /// <summary>Emekli kullanıcı adının ayracı (<c>"&lt;ad&gt;#&lt;Id&gt;"</c>). Benzersizliği ayraç değil satırın Id'si sağlar.</summary>
    public const char RetiredSeparator = '#';

    /// <summary>
    /// Bekleyen yönlendirmeli kopyanın emekli kullanıcı adı: zaten emekliyse aynısı (tekrarı zararsız); değilse önek + ayraç + Id.
    /// Toplam <see cref="ServerCustomerRule.MaxUsernameLength"/>'i aşmaz: önek gerekirse kırpılır, vekil çifti bölünmez. Böylece
    /// satırın sunucu sınırı (<see cref="ServerCustomerRule.IsServerAcceptable"/>, ödeme sahibi adaylığı) emeklilikle değişmez.
    /// </summary>
    public static string RetiredUsernameOf(string username, string id)
    {
        var suffix = RetiredSeparator + id;
        if (username.EndsWith(suffix, System.StringComparison.Ordinal)) return username;
        var room = System.Math.Max(0, ServerCustomerRule.MaxUsernameLength - suffix.Length);
        if (username.Length > room)
            username = username[..(room > 0 && char.IsHighSurrogate(username[room - 1]) ? room - 1 : room)];
        return username + suffix;
    }

    /// <summary>
    /// <see cref="RetiredUsernameOf"/>'un tersi: <paramref name="username"/>, <paramref name="id"/>'li satırın emekli adıysa
    /// emeklilikten önceki ad; değilse (Id bilinmiyorsa da) aynısı. Özgün ad sunucu sınırına sığmak için kırpıldıysa (ayraç ve
    /// 32 haneli Id'yle toplam 128'i aştıysa, yani 95 karakterden uzunsa) kırpılmış önek döner. Yalnız gösterim ve tel içindir;
    /// yerel eşleşme emekli adı kullanmayı sürdürür.
    /// </summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(username))]
    public static string? UnretiredUsernameOf(string? username, string? id)
    {
        if (username is null || string.IsNullOrEmpty(id)) return username;
        var suffixLength = id.Length + 1;
        return username.Length >= suffixLength
               && username[^suffixLength] == RetiredSeparator
               && username.EndsWith(id, System.StringComparison.Ordinal)
            ? username[..^suffixLength]
            : username;
    }

    // ── Gösterim: İNSANA gösterilen tanıtıcı (ortak sözleşme 2026-12-19) ──────────────────────
    // YouTube müşterisinin kalıcı kimliği kanal kimliğidir (Username = "UC…", 24 karakter); okunabilir
    // ad (@handle) DisplayName'de durur. Kimlik saklanır ve kimlik olarak kullanılmaya devam eder
    // (eşleştirme, tekil indeks, senkron, moderasyon); ekrana, kâğıda ve giden metne handle basılır.
    // Sunucudaki CustomerHandle (OrderDeck.LicenseServer/Domain) ve panel aynı dört basamağı uygular:
    // biri değişirse öbürleri de değişmeli. Buradaki çıktılar YALNIZ gösterimdir, kimlik değildir.

    /// <summary>YouTube kanal kimliğinin uzunluğu: <c>UC</c> + 22 karakter.</summary>
    public const int YouTubeChannelIdLength = 24;

    /// <summary>Okunabilir adı bilinmeyen kanal kimliğinin yer tutucusunun öneki; ardından kimliğin son
    /// <see cref="YouTubeFallbackTailLength"/> karakteri gelir (<c>YouTube …a1B2</c>).</summary>
    public const string YouTubeFallbackPrefix = "YouTube …";

    /// <summary>Yer tutucuya giren son karakter sayısı (iki müşteriyi ayırt etmeye yeter).</summary>
    public const int YouTubeFallbackTailLength = 4;

    /// <summary>
    /// Kullanıcı adı bir YouTube kanal kimliği mi: <c>^UC[A-Za-z0-9_-]{22}$</c> kalıbına birebir uyuyor (kırpılmaz,
    /// büyük-küçük harf duyarlı) VE platform <c>youtube</c> (kırpılmış, harf duyarsız) ya da bilinmiyor (null, boş,
    /// yalnız boşluk). Başka platformun <c>UC…</c> biçimli kullanıcı adı kanal kimliği sayılmaz: orada kullanıcı adı
    /// zaten okunabilir addır.
    /// </summary>
    public static bool IsYouTubeChannelId(string? platform, string? username)
    {
        if (username is null || username.Length != YouTubeChannelIdLength) return false;
        if (username[0] != 'U' || username[1] != 'C') return false;
        for (var i = 2; i < username.Length; i++)
        {
            var c = username[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-')) return false;
        }
        var trimmed = platform?.Trim();
        return string.IsNullOrEmpty(trimmed)
               || string.Equals(trimmed, "youtube", System.StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gösterilecek tanıtıcı (handle), dört basamak:
    /// <list type="number">
    ///   <item>Kullanıcı adı kanal kimliği değilse (<see cref="IsYouTubeChannelId"/>) kullanıcı adı aynen: öbür
    ///   platformlar ve kanal kimliğiyle kayıtlı olmayan YouTube satırları (formdan açılan satırda kullanıcı adı
    ///   zaten handle'dır, görünen ad Ad Soyad olabilir).</item>
    ///   <item>Kanal kimliğiyse ve görünen ad boş değilse (<see cref="HasShownName"/>: yalnız boşluk ve kanal kimliği
    ///   biçimindeki değer boş sayılır) görünen ad aynen: başındaki <c>@</c> korunur, eklenmez, silinmez.</item>
    ///   <item>Görünen ad boşsa ve Ad Soyad biliniyorsa Ad Soyad (aynı denetimle: kimlik biçimindeki Ad Soyad da
    ///   boş sayılır).</item>
    ///   <item>Hiçbiri yoksa <c>YouTube …XXXX</c> (kanal kimliğinin son dört karakteri). Kanal kimliğinin tamamı
    ///   hiçbir zaman ana metin olarak basılmaz.</item>
    /// </list>
    /// Kanal kimliği olmayan satırda sonuç bu kuraldan önceki hâliyle aynıdır (kullanıcı adı): kural yalnız kanal
    /// kimlikli YouTube satırının görünümünü değiştirir.
    /// </summary>
    /// <param name="platform">Platform; bilinmiyorsa null (kalıba uyan kullanıcı adı yine kanal kimliği sayılır).</param>
    /// <param name="username">Saklanan kullanıcı adı (kimlik). Null gelirse boş metin döner: silinmiş müşteride kural
    /// çağrılmaz, o davranış çağıranındır.</param>
    /// <param name="displayName">Platform takma adı (sohbetteki ad).</param>
    /// <param name="fullName">Ad Soyad; çağıranın elinde yoksa (ör. etiket satırı) verilmez.</param>
    public static string HandleOf(string? platform, string? username, string? displayName, string? fullName = null)
    {
        if (username is null) return string.Empty;
        if (!IsYouTubeChannelId(platform, username)) return username;
        if (HasShownName(platform, displayName)) return displayName;
        // Ek 2: Ad Soyad da kimlik biçimindeyse (kırpılmış) boş sayılır, yer tutucuya düşülür.
        if (HasShownName(platform, fullName)) return fullName;
        return YouTubeFallbackPrefix + username[^YouTubeFallbackTailLength..];
    }

    /// <summary>
    /// Liste ve başlıkta gösterilecek ad: görünen ad boş değilse (<see cref="HasShownName"/>) o, yoksa
    /// <see cref="HandleOf"/>. "Görünen ad boşsa kullanıcı adı" diyen bütün yerlerin tek tanımı: sıra aynı kalır,
    /// yalnız düşüş ham kullanıcı adı yerine kuralın çıktısıdır — kanal kimliği yerine Ad Soyad ya da yer tutucu.
    /// </summary>
    public static string NameOf(string? platform, string? username, string? displayName, string? fullName = null)
        => HasShownName(platform, displayName) ? displayName : HandleOf(platform, username, displayName, fullName);

    /// <summary>
    /// Görünen ad basılabilir mi: boş değil (yalnız boşluk boş sayılır) VE kendisi bir kanal kimliği değil. Kanal
    /// kimliği biçimindeki görünen ad BOŞ sayılır (ortak sözleşmenin eki): kimlik bu yoldan da basılmaz, bir sonraki
    /// basamağa düşülür. Kalıp denetimi <see cref="IsYouTubeChannelId"/> ile aynıdır (platform youtube ya da
    /// bilinmiyor): başka platformun <c>UC…</c> biçimli görünen adı eskisi gibi basılır.
    /// </summary>
    public static bool HasShownName(string? platform,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? displayName)
        => !string.IsNullOrWhiteSpace(displayName) && !IsYouTubeChannelId(platform, displayName.Trim());
}
