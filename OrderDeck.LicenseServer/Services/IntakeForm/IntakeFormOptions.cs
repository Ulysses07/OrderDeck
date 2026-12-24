namespace OrderDeck.LicenseServer.Services.IntakeForm;

/// <summary>
/// Kayıt formunun ayarları. Bölüm <c>IntakeForm</c>; compose'da ortam değişkeni <c>IntakeForm__CompanyInvoiceEnabled</c>.
/// Form sayfası <c>IOptionsMonitor</c> ile her GET ve POST'ta okur. Bağlama hoşgörülü (Program.cs, F1 incelemesi): değer
/// yalnız <c>bool.TryParse</c> tutarsa kullanılır, okunamayan değer (ör. "evet", "1") kapalı sayılır ve açılışta bir kez
/// uyarılır. Bağlayıcı böyle bir değerde her okumada atar, form (müşterinin tek kayıt yolu) GET ve POST'ta 500 dönerdi.
/// Bölüm bağlayıcıyla bağlanmaz: her özellik Program.cs'teki Configure'da elle okunur; yeni özellik orada eklenmeli (bool
/// ise <see cref="ReadEnabled"/> gibi hoşgörülü).
/// </summary>
public sealed class IntakeFormOptions
{
    public const string Section = "IntakeForm";

    /// <summary>Anahtarın yapılandırma yolu (ortamda <c>IntakeForm__CompanyInvoiceEnabled</c>).</summary>
    public const string CompanyInvoiceEnabledKey = Section + ":" + nameof(CompanyInvoiceEnabled);

    /// <summary>Şirket adına fatura (spec 2026-12-23 §7), varsayılan kapalı. Açıkken form "Fatura türü: Bireysel |
    /// Kurumsal" bölümünü çizer ve Kurumsal gönderimin fatura bilgisini kayda yazar. Kapalıyken bölüm çizilmez (TC Kimlik
    /// No alanı bugünkü yerinde, bugünkü hâliyle), gelen fatura değerleri düşer ve kayıtta fatura kolonları boş kalır.
    /// Masaüstü anahtarı bilmez; fatura bloğunu tanıyan masaüstü sürümü bütün bilgisayarlara yayılmadan açılmaz (§11).</summary>
    public bool CompanyInvoiceEnabled { get; set; }

    /// <summary>Anahtarın hoşgörülü okunuşu: yalnız <c>bool.TryParse</c>'ın <c>true</c> okuduğu değer (harf duyarsız) açar;
    /// yok, boş ya da okunamayan değer kapalıdır, atmaz.</summary>
    public static bool ReadEnabled(string? raw) => bool.TryParse(raw, out var enabled) && enabled;

    /// <summary>Değer yazılmış ama <c>true</c>/<c>false</c> değil: kapalı sayılır, açılışta uyarılır. Yok ya da boş değer
    /// belgelenmiş varsayılandır (kapalı), uyarı gerektirmez.</summary>
    public static bool IsUnreadable(string? raw) => !string.IsNullOrWhiteSpace(raw) && !bool.TryParse(raw, out _);
}
