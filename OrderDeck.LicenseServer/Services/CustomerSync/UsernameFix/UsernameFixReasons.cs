namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin ret ve hata kodları (spec 2026-12-22 §6, §16). İlk on bir sabit önizlemenin <c>reasons[]</c>'ı ve 409
/// <c>not-eligible</c>'ın <c>reasons</c> uzantısıdır; panel her birini Türkçe cümleye çevirir. Burada spec §6 tablosunun
/// sırasıyla durur, <see cref="UsernameFixSubjectReader.ReasonsAsync"/> bulduklarını bu sırayla döner. Sipariş ve kargo dosyası
/// için ret kodu yoktur (S6). Kalanlar ProblemDetails başlıklarıdır; <see cref="NotFound"/> yanıtta kodsuz 404'tür.
/// </summary>
public static class UsernameFixReasons
{
    /// <summary>T ile R aynı hesap. Tek başına döner: öbür koşullara bakılmaz.</summary>
    public const string SameAccount = "same-account";

    /// <summary>Platformlar farklı: farklı platformdaki hesapları bağlamak <c>GroupId</c>'nin işidir.</summary>
    public const string DifferentPlatform = "different-platform";

    /// <summary>R kopya (<c>MergedIntoId</c> dolu): arama yalnız asıl kayıt döner, arada kopya olduysa seçim bayattır.</summary>
    public const string RealNotCanonical = "real-not-canonical";

    /// <summary>T KVKK ile silinmiş: silinmişlik R'ye yayılırdı.</summary>
    public const string WrongPurged = "wrong-purged";

    /// <summary>R KVKK ile silinmiş: silinmiş satıra alan yazılmaz.</summary>
    public const string RealPurged = "real-purged";

    /// <summary>T uygulamadan açılmış geçici satır (<c>CreatedByShopper</c>); o satırların kendi devralma yolu var.</summary>
    public const string WrongShopperCreated = "wrong-shopper-created";

    /// <summary>R uygulamadan açılmış geçici satır (<c>CreatedByShopper</c>).</summary>
    public const string RealShopperCreated = "real-shopper-created";

    /// <summary>Telefonlar farklı (S3): satır kuralı bağlayıcı, kişi kuralı yalnız ret ekler.</summary>
    public const string PhonesDiffer = "phones-differ";

    /// <summary>T'nin anahtarında kaldırılmamış takma ad var; takma ad indeksinin ihlali de bu koda çevrilir.</summary>
    public const string AliasExists = "alias-exists";

    /// <summary>T'nin kendi satırında açık ödeme isteği var ve T ile R aynı grupta değil: saklı kişi anahtarı bölünürdü.</summary>
    public const string OpenPaymentRequest = "open-payment-request";

    /// <summary>Grup kuralı bir üyenin kişi anahtarını değiştiriyor ve o kişide açık ödeme isteği var.</summary>
    public const string PersonKeyChangeOpenRequest = "person-key-change-open-request";

    /// <summary>Anahtar kapalı, Id GUID değil, başka kiracının ya da projeksiyonu yok: yanıt kodsuz 404'tür, bu değer
    /// yalnız sunucunun içinde dolaşır.</summary>
    public const string NotFound = "not-found";

    /// <summary>409: T ile R aynı kiracının farklı lisanslarında.</summary>
    public const string DifferentLicense = "different-license";

    /// <summary>409: T zaten başka bir kaydın kopyası; gövdede <c>canonicalId</c> T'nin güncel asıl kaydıdır.</summary>
    public const string AlreadyMergedElsewhere = "already-merged-elsewhere";

    /// <summary>409: müşteri, kargo ya da yazımın anahtar kilidi zaman aşımına uğradı (Kaldır'da yalnız anahtar kilidi);
    /// yeniden denemek güvenlidir.</summary>
    public const string Busy = "busy";

    /// <summary>409: önizlemeden sonra bilgi değişti (sürüm belirteci, üye kümesi ya da jeton çakışması).</summary>
    public const string Stale = "stale";

    /// <summary>409: ön koşullar kilit altında tutmadı; gövdede <c>reasons</c> yukarıdaki kodlardandır.</summary>
    public const string NotEligible = "not-eligible";

    /// <summary>400: gövde bozuk ya da seçim gerektiren birimin seçimi eksik.</summary>
    public const string InvalidRequest = "invalid-request";
}
