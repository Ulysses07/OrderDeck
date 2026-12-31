using FluentAssertions;
using OrderDeck.LicenseServer.Pages.Public;
using OrderDeck.LicenseServer.Services.IntakeForm;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.IntakeForm;

/// <summary>
/// Kayıt formunun "Fatura türü: Kurumsal" tarafının sunucu kuralları (spec 2026-12-23 §6). Hata anahtarları formun girdi
/// özellik adlarıdır (sayfa önüne <c>Input.</c> ekler); iletiler istemci aynasıyla birebir, burada düz metinle bağlı.
/// Vergi numaraları her koşuda üretilir (<see cref="TestVkn"/>, <see cref="TestTckn"/>): depoya numara şekilli dize girmez.
/// </summary>
public class CompanyInvoiceRulesTests
{
    private const string Title = "Örnek Tekstil Ltd. Şti.";
    private const string TaxOffice = "Kozyatağı";
    private const string Address = "Atatürk Cad. No:12";

    private const string TaxNumberKey = nameof(IntakeFormModel.IntakeFormInput.InvoiceTaxNumber);
    private const string TaxOfficeKey = nameof(IntakeFormModel.IntakeFormInput.InvoiceTaxOffice);
    private const string TitleKey = nameof(IntakeFormModel.IntakeFormInput.InvoiceTitle);
    private const string CityKey = nameof(IntakeFormModel.IntakeFormInput.InvoiceCity);
    private const string DistrictKey = nameof(IntakeFormModel.IntakeFormInput.InvoiceDistrict);
    private const string AddressKey = nameof(IntakeFormModel.IntakeFormInput.InvoiceAddress);

    // Vergi no VknValidator'dan geçer, iletisi olduğu gibi InvoiceTaxNumber anahtarına düşer (iletilerin metni
    // VknValidatorTests'te bağlı). 9 rakam, "0" + 10 rakam, kontrol hanesi tutmayan VKN ve TCKN gövdede üretilir; satır
    // etiketini taşır (InputOf).
    public static TheoryData<string, string> TaxNumberCases => new()
    {
        { "", VknValidator.RequiredMessage },
        { "12a4567890", VknValidator.DigitsMessage },
        { "dokuz-hane", VknValidator.LengthMessage },
        { "vkn-kontrol-hanesi-bozuk", VknValidator.VknInvalidMessage },
        { "sifirla-baslayan-on-bir-hane", VknValidator.SoleLeadingZeroMessage },
        { "tckn-kontrol-hanesi-bozuk", VknValidator.SoleInvalidMessage },
    };

    [Theory]
    [MemberData(nameof(TaxNumberCases))]
    public void Vergi_no_iletileri(string label, string message)
    {
        var result = CompanyInvoiceRules.Evaluate(
            InputOf(label), TaxOffice, Title, eInvoiceDeclared: false, sameAsShipping: true, null, null, null);

        result.Invoice.Should().BeNull();
        Errors(result).Should().Equal(Error(TaxNumberKey, message));
    }

    // Daire ve unvan kırpılır: yalnız boşluk boş sayılır. Sınır kırpılmış metne uygulanır (sınırdaki değer
    // Gecerli_girdi_kirpilmis_ve_listedeki_yazimla_doner'de geçer).
    public static TheoryData<string, string, string> OfficeAndTitleCases => new()
    {
        { TaxOfficeKey, "", "Vergi dairesi gerekli." },
        { TaxOfficeKey, "  ", "Vergi dairesi gerekli." },
        { TaxOfficeKey, new string('d', 101), "En fazla 100 karakter" },
        { TitleKey, "", "Firma adı gerekli." },
        { TitleKey, "  ", "Firma adı gerekli." },
        { TitleKey, new string('u', 201), "En fazla 200 karakter" },
    };

    [Theory]
    [MemberData(nameof(OfficeAndTitleCases))]
    public void Daire_ve_unvan_iletileri(string field, string value, string message)
    {
        var result = CompanyInvoiceRules.Evaluate(
            TestVkn.NewValid(),
            field == TaxOfficeKey ? value : TaxOffice,
            field == TitleKey ? value : Title,
            eInvoiceDeclared: false, sameAsShipping: true, null, null, null);

        result.Invoice.Should().BeNull();
        Errors(result).Should().Equal(Error(field, message));
    }

    // "Kargo adresiyle aynı" işaretsizken il, ilçe ve adres zorunlu. İl listeden (TurkeyRegions), ilçe yalnız il
    // tutunca o ilin listesinden denetlenir; il satırlarında geçerli ilçe verilir, yine de yalnız il hatası döner.
    public static TheoryData<string, string, string> SeparateAddressCases => new()
    {
        { CityKey, "", "Fatura ili seçin." },
        { CityKey, "Atlantis", "Listeden bir il seçin." },
        { DistrictKey, "", "Fatura ilçesi seçin." },
        { DistrictKey, "Çankaya", "İstanbul iline ait bir ilçe seçin." },
        { AddressKey, "", "Fatura adresi gerekli." },
        { AddressKey, new string('a', 501), "En fazla 500 karakter" },
    };

    [Theory]
    [MemberData(nameof(SeparateAddressCases))]
    public void Ayri_fatura_adresi_iletileri(string field, string value, string message)
    {
        var result = CompanyInvoiceRules.Evaluate(
            TestVkn.NewValid(), TaxOffice, Title, eInvoiceDeclared: false, sameAsShipping: false,
            city: field == CityKey ? value : "İstanbul",
            district: field == DistrictKey ? value : "Kadıköy",
            address: field == AddressKey ? value : Address);

        result.Invoice.Should().BeNull();
        Errors(result).Should().Equal(Error(field, message));
    }

    // "Fatura ilçesi seçin." yalnız il seçiliyken: il boşken ilçe hiç denetlenmez (istemci aynasıyla aynı).
    [Fact]
    public void Il_bosken_yalniz_il_hatasi_doner()
    {
        foreach (var city in new[] { "", "   ", null })
        {
            var result = CompanyInvoiceRules.Evaluate(
                TestVkn.NewValid(), TaxOffice, Title, eInvoiceDeclared: false, sameAsShipping: false,
                city: city, district: "", address: Address);

            Errors(result).Should().Equal(Error(CityKey, "Fatura ili seçin."));
        }
    }

    [Fact]
    public void Gecerli_girdi_kirpilmis_ve_listedeki_yazimla_doner()
    {
        var vkn = TestVkn.NewValid();

        var result = CompanyInvoiceRules.Evaluate(
            $"  {vkn} ", $"  {TaxOffice}  ", $"  {Title}  ", eInvoiceDeclared: true, sameAsShipping: false,
            city: "istanbul", district: "kadıköy", address: $"  {Address}  ");

        result.Errors.Should().BeEmpty();
        result.Invoice.Should().Be(new CompanyInvoice(
            Title, vkn, TaxOffice, EInvoiceDeclared: true, AddressSameAsShipping: false,
            City: "İstanbul", District: "Kadıköy", Address: Address));

        // Sınır kırpılmış metne uygulanır: tam sınırdaki değer dış boşlukla da geçer.
        var atLimit = CompanyInvoiceRules.Evaluate(
            vkn, $" {new string('d', 100)} ", $" {new string('u', 200)} ", eInvoiceDeclared: false,
            sameAsShipping: false, city: "İstanbul", district: "Kadıköy", address: $" {new string('a', 500)} ");

        atLimit.Errors.Should().BeEmpty();
        atLimit.Invoice!.TaxOffice.Should().Be(new string('d', 100));
        atLimit.Invoice.Title.Should().Be(new string('u', 200));
        atLimit.Invoice.Address.Should().Be(new string('a', 500));
    }

    // İşaretliyken fatura il/ilçe/adresi ne denetlenir ne taşınır: gelen değer ne olursa olsun üçü null.
    [Fact]
    public void Ayni_isaretliyken_fatura_adresi_null_ve_denetlenmez()
    {
        var result = CompanyInvoiceRules.Evaluate(
            TestVkn.NewValid(), TaxOffice, Title, eInvoiceDeclared: false, sameAsShipping: true,
            city: "Atlantis", district: "Çankaya", address: new string('a', 501));

        result.Errors.Should().BeEmpty();
        result.Invoice!.AddressSameAsShipping.Should().BeTrue();
        result.Invoice.City.Should().BeNull();
        result.Invoice.District.Should().BeNull();
        result.Invoice.Address.Should().BeNull();
    }

    [Fact]
    public void Birden_cok_hata_birlikte_doner_ve_Invoice_null()
    {
        var result = CompanyInvoiceRules.Evaluate(
            "", "", "", eInvoiceDeclared: true, sameAsShipping: false,
            city: "İstanbul", district: "", address: "");

        result.Invoice.Should().BeNull();
        Errors(result).Should().BeEquivalentTo(
            Error(TaxNumberKey, VknValidator.RequiredMessage),
            Error(TaxOfficeKey, "Vergi dairesi gerekli."),
            Error(TitleKey, "Firma adı gerekli."),
            Error(DistrictKey, "Fatura ilçesi seçin."),
            Error(AddressKey, "Fatura adresi gerekli."));
    }

    private static IEnumerable<string> Errors(CompanyInvoiceResult result)
        => result.Errors.Select(e => Error(e.Key, e.Value));

    private static string Error(string key, string message) => $"{key} → {message}";

    /// <summary>Teori satırının vergi nosu. Satırlar üretilen numarayı değil etiketini taşır: xUnit satırın değerini testin
    /// görünen adına koyar, CI bu adları her koşuda herkese açık günlüğe basardı (her seferinde kontrol haneli yeni bir
    /// numara) ve ad keşiften keşfe değişirdi. Sabit satırlar olduğu gibi geçer; bilinmeyen etiket atar.</summary>
    private static string InputOf(string label) => label switch
    {
        "dokuz-hane" => TestPhone.Digits(9),
        "vkn-kontrol-hanesi-bozuk" => TestVkn.WithWrongCheckDigit(),
        "sifirla-baslayan-on-bir-hane" => "0" + TestPhone.Digits(10),
        "tckn-kontrol-hanesi-bozuk" => WithLastDigitPlusOne(TestTckn.NewValid()),
        "" or "12a4567890" => label,
        _ => throw new ArgumentOutOfRangeException(nameof(label), label, "bilinmeyen satır etiketi"),
    };

    /// <summary>Son hanesi bir artırılmış (mod 10) kopya: kontrol hanesi artık tutmaz.</summary>
    private static string WithLastDigitPlusOne(string number)
        => number[..^1] + (char)('0' + (number[^1] - '0' + 1) % 10);
}
