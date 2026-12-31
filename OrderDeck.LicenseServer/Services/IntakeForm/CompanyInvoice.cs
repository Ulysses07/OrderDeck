namespace OrderDeck.LicenseServer.Services.IntakeForm;

/// <summary>
/// Kurumsal gönderimin doğrulanmış fatura bilgisi (spec 2026-12-23 §6, §7): metinler kırpılmış, il ve ilçe
/// <see cref="TurkeyRegions"/> listesindeki yazımıyla. Tür ayrı alan değildir, vergi nosunun uzunluğundan okunur: 10 hane
/// şirket (VKN), 11 hane şahıs şirketi (sahibinin TC kimlik nosu). <see cref="AddressSameAsShipping"/> işaretliyken fatura
/// il, ilçe ve adresi null'dır (fatura kargo adresine kesilir). Vergi no kişisel veridir: TCKN gibi şifreli saklanır,
/// WhatsApp taslağına ve günlüğe girmez.
/// </summary>
public sealed record CompanyInvoice(
    string Title,
    string TaxNumber,
    string TaxOffice,
    bool EInvoiceDeclared,
    bool AddressSameAsShipping,
    string? City,
    string? District,
    string? Address);

/// <summary>
/// <see cref="CompanyInvoiceRules.Evaluate"/>'in sonucu. Hata yoksa <see cref="Invoice"/> dolu ve <see cref="Errors"/> boş;
/// varsa <see cref="Invoice"/> null ve bütün hatalar birlikte. Anahtarlar formun girdi özellik adlarıdır
/// (<c>InvoiceTaxNumber</c> …); sayfa önüne <c>Input.</c> ekler.
/// </summary>
public sealed record CompanyInvoiceResult(CompanyInvoice? Invoice, IReadOnlyList<KeyValuePair<string, string>> Errors);

/// <summary>
/// "Fatura türü: Kurumsal" tarafının sunucu kuralları (spec 2026-12-23 §6). Sunucu tek otoritedir; istemci aynası aynı
/// kuralları ve aynı Türkçe iletileri gösterir (ortak iletiler bu sınıfın ve <see cref="VknValidator"/>'ın sabitleri).
/// Form yalnız anahtar açık ve Kurumsal seçiliyken çağırır; Bireysel seçimde bu kurallar hiç koşmaz.
/// </summary>
public static class CompanyInvoiceRules
{
    public const string TaxOfficeRequiredMessage = "Vergi dairesi gerekli.";

    public const string TitleRequiredMessage = "Firma adı gerekli.";

    public const string InvoiceCityRequiredMessage = "Fatura ili seçin.";

    /// <summary>Yalnız fatura ili seçili ve listede bulunmuşken; il boşken ilçe denetlenmez.</summary>
    public const string InvoiceDistrictRequiredMessage = "Fatura ilçesi seçin.";

    public const string InvoiceAddressRequiredMessage = "Fatura adresi gerekli.";

    // Formun girdi özellik adları (IntakeFormModel.IntakeFormInput); sayfa hatayı "Input." önekiyle o alana bağlar.
    private const string TaxNumberKey = "InvoiceTaxNumber";
    private const string TaxOfficeKey = "InvoiceTaxOffice";
    private const string TitleKey = "InvoiceTitle";
    private const string CityKey = "InvoiceCity";
    private const string DistrictKey = "InvoiceDistrict";
    private const string AddressKey = "InvoiceAddress";

    // Sunucu kolonlarının sınırları (IntakeFormSubmissions); tarayıcıda maxlength aynı sınırı uygular.
    private const int TitleMax = 200;
    private const int TaxOfficeMax = 100;
    private const int AddressMax = 500;

    /// <summary>
    /// Kurumsal tarafı doğrular. Vergi no <see cref="VknValidator.Normalize"/> + <see cref="VknValidator.Validate"/>;
    /// vergi dairesi ve unvan kırpılır, boşsa zorunluluk iletisi, sınırı aşarsa "En fazla N karakter".
    /// <paramref name="sameAsShipping"/> false ise il listeden (boş → <see cref="InvoiceCityRequiredMessage"/>, listede
    /// yok → "Listeden bir il seçin."), il tutunca ilçe o ilin listesinden (boş → <see cref="InvoiceDistrictRequiredMessage"/>,
    /// yok → "{il} iline ait bir ilçe seçin."), adres kırpılır (boş → <see cref="InvoiceAddressRequiredMessage"/>, 500'ü
    /// aşarsa "En fazla 500 karakter"). true ise il, ilçe ve adres null kalır ve denetlenmez.
    /// </summary>
    public static CompanyInvoiceResult Evaluate(
        string? taxNumber, string? taxOffice, string? title, bool eInvoiceDeclared, bool sameAsShipping,
        string? city, string? district, string? address)
    {
        var errors = new List<KeyValuePair<string, string>>();

        var normalizedTaxNumber = VknValidator.Normalize(taxNumber);
        if (VknValidator.Validate(normalizedTaxNumber) is { } taxNumberError)
            errors.Add(new(TaxNumberKey, taxNumberError));

        var office = RequiredText(taxOffice, TaxOfficeKey, TaxOfficeRequiredMessage, TaxOfficeMax, errors);
        var name = RequiredText(title, TitleKey, TitleRequiredMessage, TitleMax, errors);

        string? invoiceCity = null, invoiceDistrict = null, invoiceAddress = null;
        if (!sameAsShipping)
        {
            invoiceCity = TurkeyRegions.MatchCity(city);
            if (invoiceCity is null)
            {
                errors.Add(new(CityKey, string.IsNullOrWhiteSpace(city)
                    ? InvoiceCityRequiredMessage
                    : "Listeden bir il seçin."));
            }
            else
            {
                invoiceDistrict = TurkeyRegions.MatchDistrict(invoiceCity, district);
                if (invoiceDistrict is null)
                {
                    errors.Add(new(DistrictKey, string.IsNullOrWhiteSpace(district)
                        ? InvoiceDistrictRequiredMessage
                        : $"{invoiceCity} iline ait bir ilçe seçin."));
                }
            }

            invoiceAddress = RequiredText(address, AddressKey, InvoiceAddressRequiredMessage, AddressMax, errors);
        }

        if (errors.Count > 0) return new CompanyInvoiceResult(null, errors);

        return new CompanyInvoiceResult(
            new CompanyInvoice(
                name!, normalizedTaxNumber!, office!, eInvoiceDeclared, sameAsShipping,
                invoiceCity, invoiceDistrict, invoiceAddress),
            errors);
    }

    /// <summary>Kırpılmış zorunlu metin; boş ya da sınırı aşan değerde hatayı ekleyip null döner.</summary>
    private static string? RequiredText(
        string? raw, string key, string requiredMessage, int max, List<KeyValuePair<string, string>> errors)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            errors.Add(new(key, requiredMessage));
            return null;
        }

        if (value.Length > max)
        {
            errors.Add(new(key, $"En fazla {max} karakter"));
            return null;
        }

        return value;
    }
}
