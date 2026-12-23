namespace OrderDeck.LicenseServer.Services.IntakeForm;

/// <summary>
/// Kayıt formunun ayarları. Bölüm <c>IntakeForm</c>; compose'da ortam değişkeni <c>IntakeForm__CompanyInvoiceEnabled</c>.
/// Form sayfası <c>IOptionsMonitor</c> ile her GET ve POST'ta okur.
/// </summary>
public sealed class IntakeFormOptions
{
    public const string Section = "IntakeForm";

    /// <summary>Şirket adına fatura (spec 2026-12-23 §7), varsayılan kapalı. Açıkken form "Fatura türü: Bireysel |
    /// Kurumsal" bölümünü çizer ve Kurumsal gönderimin fatura bilgisini kayda yazar. Kapalıyken bölüm çizilmez (TC Kimlik
    /// No alanı bugünkü yerinde, bugünkü hâliyle), gelen fatura değerleri düşer ve kayıtta fatura kolonları boş kalır.
    /// Masaüstü anahtarı bilmez; fatura bloğunu tanıyan masaüstü sürümü bütün bilgisayarlara yayılmadan açılmaz (§11).</summary>
    public bool CompanyInvoiceEnabled { get; set; }
}
