namespace OrderDeck.Core.Customers;

public sealed record Customer(
    string Id,
    string Platform,
    string Username,
    string? DisplayName,
    string? AvatarUrl,
    long FirstSeenAt,
    long LastSeenAt,
    bool IsBlacklisted,
    string? BlacklistReason,
    string? Notes,
    int TotalLabelsPrinted,
    decimal TotalAmount,
    long? BlacklistedAt,
    string? Address,
    string? Phone,   // Phase 4g
    // Kargo PR F (2026-05-11): vendor "Alıcı Ödemeli" seçimi sonrası true.
    // Print template etikete "ALICI ÖDEMELİ" kırmızı yazı render eder.
    // Sticky flag — vendor müşterinin sevkıyatı bitince Customer detail
    // dialog'tan (gelecek) veya direkt SQL ile clear eder. MVP compromise.
    bool RecipientPaysActive = false,
    // Intake form çoklu-platform (2026-07-20): aynı kişinin farklı platform
    // satırlarını bağlayan grup kimliği. Null = gruplanmamış (tekil kimlik).
    // Kara liste/çekiliş grup-bazlı kontrol için kullanılır.
    string? GroupId = null,
    string? Email = null,
    string? Tckn = null,
    bool WhatsAppConsent = false,
    bool SmsConsent = false,
    // Kayıt formundaki gerçek Ad Soyad. DisplayName'den ayrı: chat satırlarında
    // DisplayName platform takma adıdır; bu alan formun verdiği gerçek ismi tutar.
    string? FullName = null,
    // Adresin il/ilçe parçaları (2026-08-03). e-Fatura şablonu ayrı kolon
    // istiyor, Address ise yalnız kalanı (mahalle/cadde/no) tutuyor.
    // Bu tarihten önceki kayıtlarda null; tüm adres Address'te.
    string? City = null,
    string? District = null,
    // N03-g (2026-09-12): sunucu projeksiyonu delta imleci. LastSeenAt "müşteri
    // en son ne zaman görüldü" iş zamanıdır (saatle geri de gidebilir);
    // SyncSeq ise yalnızca "bu satırın senkronlanma sırası" — tablo genelinde
    // kesin artan, saatten tamamen bağımsız. Göç 036'daki tetikleyiciler yazar,
    // uygulama kodu ASLA set etmez (bu yüzden Insert'te de gönderilmiyor).
    long SyncSeq = 0,
    // Şirket adına fatura bloğu (göç 056, spec 2026-12-23 §8): vergi nosu boşsa null. Tek damgalı tek birim;
    // damga doluyken blok null ise kaldırılmış. Kart ve Dönem Raporu kişi düzeyinde InvoiceBlockRule ile okur.
    // Insert bu iki alanı yazmaz.
    InvoiceBlock? Invoice = null,
    long? InvoiceChangedAt = null)
{
    /// <summary>Operatöre gösterilecek ad: DisplayName varsa o, yoksa tanıtıcı
    /// (<see cref="CustomerIdentity.NameOf"/>). YouTube'da Username = channelId (kalıcı
    /// kimlik); listede okunabilir ad (DisplayName, ör. @handle) gösterilir, o da boşsa
    /// Ad Soyad ya da yer tutucu — kanal kimliğinin kendisi hiçbir zaman. Bekleyen yönlendirmeli
    /// kopyanın emekli yerel adı (göç 055) özgün adıyla basılır
    /// (<see cref="CustomerIdentity.UnretiredUsernameOf"/>); müşteriye giden ödeme mesajının adı da budur.</summary>
    public string Display => CustomerIdentity.NameOf(Platform, CustomerIdentity.UnretiredUsernameOf(Username, Id), DisplayName, FullName);
}
