using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;

namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmesinin kapatma anahtarı (spec 2026-12-22 §17). Bölüm <c>CustomerUsernameFix</c>, compose'da ortam
/// değişkeni <c>CustomerUsernameFix__Enabled</c>; okuyanlar <c>IOptionsMonitor</c> ile her istekte okur.
/// </summary>
public sealed class CustomerUsernameFixOptions
{
    public const string Section = "CustomerUsernameFix";

    /// <summary>Varsayılan kapalı. Yalnız panelin aday arama, önizleme ve uygulama uçlarını açar; kapalıyken onlar 404
    /// döner ve kartta düzeltme girişi çıkmaz. Takma ad bakışı (form, senkron itişi, Shopper), kartın "eski yazım"
    /// satırı ve çakışma uyarısı, Kaldır ve kimlik kuralı anahtardan bağımsızdır (§9): kapatmak yapılmış düzeltmeleri
    /// ve var olan takma adları durdurmaz.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Düzeltmenin müşteri kilidi kümesini ve T'nin yazımının anahtar kilidini, takma adın Kaldır'ının anahtar kilidini ve geç
    /// yazım süpürmesinin asıl kayıt kilidini bekleme süresi (spec §10, §20). Üretim varsayılanı
    /// <see cref="UsernameFixService.CustomerLockTimeout"/> (2 sn) ve değişmez; bölümde ayar yoktur. Yapılandırılabilir olması
    /// testler içindir: bekleyip başarması gereken gerçek SQL yarış testleri geniş bütçe verir (yük altında bekleyen taraf
    /// yanlış nedenle <c>busy</c> almasın), zaman aşımı testleri varsayılanda kalır. Kapatma anahtarından bağımsızdır.
    /// </summary>
    public TimeSpan LockTimeout { get; set; } = UsernameFixService.CustomerLockTimeout;

    /// <summary>
    /// Ödeme isteğinin <c>begin</c>'i ve geri doldurmasının müşteri satırı kilidini (paylaşımlı) bekleme süresi: o kilidi
    /// yalnız düzeltmenin özel kilidiyle serileşmek için alırlar (spec §10). Üretim varsayılanı
    /// <see cref="PaymentRequestRules.CustomerLockTimeout"/> (2 sn) ve değişmez; yapılandırılabilir olması
    /// <see cref="LockTimeout"/> gibi testler içindir.
    /// </summary>
    public TimeSpan PaymentRequestLockTimeout { get; set; } = PaymentRequestRules.CustomerLockTimeout;
}
