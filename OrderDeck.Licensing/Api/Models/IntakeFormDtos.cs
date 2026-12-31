namespace OrderDeck.Licensing.Api.Models;

public sealed record IntakeFormConfigDto(
    string Slug,
    string WhatsAppPhone,
    string? CustomTitle,
    bool IsActive,
    string FormUrl);

public sealed record IntakeFormUpsertRequest(
    string Slug,
    string WhatsAppPhone,
    string? CustomTitle,
    bool? IsActive);

/// <summary>Kayıt akışının satırı; sunucunun <c>IntakeFormController.SubmissionBody</c>'siyle aynı alanlar, aynı sırayla
/// (eşlik testi <c>IntakeFormSubmissionDtoParityTests</c>). Son sekiz alan şirket adına fatura bloğu (spec 2026-12-23 §7):
/// vergi no çözülmüş gelir. Blok bütün gelir ya da hiç gelmez: vergi no boşsa (gönderimde şirket bilgisi yok) ya da sunucu
/// onu çözemezse (anahtar kaybı, bozuk yük) sekiz alanın hepsi null; karışık blok yoktur. Eski sunucu bu alanları göndermez
/// (null).</summary>
public sealed record IntakeFormSubmissionDto(
    Guid Id,
    string Username,
    string FullName,
    string Address,
    string? Phone,
    DateTimeOffset SubmittedAt,
    string? YouTubeUsername = null,
    string? InstagramUsername = null,
    string? FacebookUsername = null,
    string? TikTokUsername = null,
    string? Email = null,
    string? Tckn = null,
    bool WhatsAppConsent = false,
    bool SmsConsent = false,
    string? YouTubeChannelId = null,
    string? City = null,
    string? District = null,
    string? InvoiceTitle = null,
    string? InvoiceTaxNumber = null,
    string? InvoiceTaxOffice = null,
    bool? InvoiceEInvoiceDeclared = null,
    bool? InvoiceAddressSameAsShipping = null,
    string? InvoiceCity = null,
    string? InvoiceDistrict = null,
    string? InvoiceAddress = null);
