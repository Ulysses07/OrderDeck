using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sms;

/// <summary>Toplu SMS gönderici kimliği kuralları (m.8): saf işlevler.</summary>
public class SmsSenderIdentityRulesTests
{
    private static SenderIdentityValues Valid(SenderIdentityInput input)
    {
        SmsSenderIdentityRules.Validate(input, out var values).Should().BeNull();
        values.Should().NotBeNull();
        return values!;
    }

    private static string NewName()
        => TestTaxIds.NewLetters(5) + " " + TestTaxIds.NewLetters(7);

    [Fact]
    public void Vkn_kontrol_basamagi()
    {
        for (var i = 0; i < 200; i++)
        {
            var vkn = TestTaxIds.NewVkn();
            SmsSenderIdentityRules.IsValidVkn(vkn).Should().BeTrue();
            var wrong = vkn[..9] + (char)('0' + (vkn[9] - '0' + 1) % 10);
            SmsSenderIdentityRules.IsValidVkn(wrong).Should().BeFalse();
        }
    }

    [Fact]
    public void Tacir_satiri()
    {
        var mersis = TestTaxIds.NewMersis();
        var phone = TestTaxIds.NewMobileNational();

        var values = Valid(new("Tacir", mersis[..4] + " " + mersis[4..], null, null, "0" + phone));

        values.Kind.Should().Be(SmsSenderKind.Tacir);
        values.MersisNo.Should().Be(mersis);
        SmsSenderIdentityRules.SmsLine(values).Should().Be($"MERSIS:{mersis} Tel:0{phone}");
    }

    [Fact]
    public void Esnaf_vkn_satiri()
    {
        var name = NewName();
        var vkn = TestTaxIds.NewVkn();
        var phone = TestTaxIds.NewMobileNational();

        var values = Valid(new("esnaf", null, "  " + name.Replace(" ", " \t ") + " ", vkn, "0" + phone));

        values.Kind.Should().Be(SmsSenderKind.Esnaf);
        values.Vkn.Should().Be(vkn);
        values.Tckn.Should().BeNull();
        SmsSenderIdentityRules.SmsLine(values).Should().Be($"{name} VKN:{vkn} Tel:0{phone}");
    }

    [Fact]
    public void Esnaf_tckn_satiri()
    {
        var name = NewName();
        var tckn = TestTaxIds.NewTckn();
        var phone = TestTaxIds.NewMobileNational();

        var values = Valid(new("esnaf", null, name, tckn, "0" + phone));

        values.Tckn.Should().Be(tckn);
        values.Vkn.Should().BeNull();
        SmsSenderIdentityRules.SmsLine(values).Should().Be($"{name} TCKN:{tckn} Tel:0{phone}");
    }

    [Fact]
    public void Ad_sadelesir()
    {
        SmsSenderIdentityRules.FoldName("çğıİşŞĞâîûÂÎÛ").Should().Be("cgiIsSGaiuAIU");
        SmsSenderIdentityRules.FoldName("ÇÖÜöü").Should().Be("ÇÖÜöü");

        var values = Valid(new("esnaf", null, "şığ-âî", TestTaxIds.NewVkn(), "0" + TestTaxIds.NewMobileNational()));
        SmsSenderIdentityRules.SmsLine(values).Should().StartWith("sig-ai VKN:");
    }

    [Fact]
    public void Sadelesmeyen_harf_reddedilir()
    {
        var input = new SenderIdentityInput("esnaf", null, TestTaxIds.NewLetters(4) + "\u0628",
            TestTaxIds.NewVkn(), "0" + TestTaxIds.NewMobileNational());

        SmsSenderIdentityRules.Validate(input, out var values).Should().NotBeNullOrWhiteSpace();
        values.Should().BeNull();
    }

    [Theory]
    [InlineData("tur-bos")]
    [InlineData("mersis-yok")]
    [InlineData("mersis-15-hane")]
    [InlineData("ad-yok")]
    [InlineData("ad-51-harf")]
    [InlineData("ad-rakamli")]
    [InlineData("vergi-no-9-hane")]
    [InlineData("vkn-yanlis-kontrol")]
    [InlineData("tckn-yanlis-kontrol")]
    [InlineData("telefon-906")]
    [InlineData("ad-iki-cizgi")]
    [InlineData("ad-cizgi-bosluk")]
    [InlineData("ad-tek-harf")]
    public void Gecersiz_girdiler(string durum)
    {
        var phone = "0" + TestTaxIds.NewMobileNational();
        var tacir = new SenderIdentityInput("tacir", TestTaxIds.NewMersis(), null, null, phone);
        var esnaf = new SenderIdentityInput("esnaf", null, NewName(), TestTaxIds.NewVkn(), phone);
        var input = durum switch
        {
            "tur-bos" => tacir with { Kind = null },
            "mersis-yok" => tacir with { MersisNo = null },
            "mersis-15-hane" => tacir with { MersisNo = TestPhone.Digits(15) },
            "ad-yok" => esnaf with { FullName = null },
            "ad-51-harf" => esnaf with { FullName = TestTaxIds.NewLetters(SmsSenderIdentityRules.FullNameMax + 1) },
            "ad-rakamli" => esnaf with { FullName = NewName() + TestPhone.Digits(1) },
            "ad-iki-cizgi" => esnaf with { FullName = "--" },
            "ad-cizgi-bosluk" => esnaf with { FullName = "- -" },
            "ad-tek-harf" => esnaf with { FullName = TestTaxIds.NewLetters(1) + "-" },
            "vergi-no-9-hane" => esnaf with { TaxNumber = TestPhone.Digits(9) },
            "vkn-yanlis-kontrol" => esnaf with { TaxNumber = BumpLast(TestTaxIds.NewVkn()) },
            "tckn-yanlis-kontrol" => esnaf with { TaxNumber = BumpLast(TestTaxIds.NewTckn()) },
            "telefon-906" => tacir with { ContactPhone = "+906" + TestPhone.Digits(9) },
            _ => throw new ArgumentOutOfRangeException(nameof(durum)),
        };

        SmsSenderIdentityRules.Validate(input, out var values).Should().NotBeNullOrWhiteSpace();
        values.Should().BeNull();
    }

    [Fact]
    public void Telefon_bicimleri()
    {
        var n = TestTaxIds.NewMobileNational();
        var mersis = TestTaxIds.NewMersis();

        foreach (var phone in new[] { "0" + n, "+90" + n, n, "0 " + n[..3] + " " + n[3..] })
            Valid(new("tacir", mersis, null, null, phone)).ContactPhoneE164.Should().Be("+90" + n);

        var special = "850" + TestPhone.Digits(7);
        Valid(new("tacir", mersis, null, null, "0" + special)).ContactPhoneE164.Should().Be("+90" + special);

        SmsSenderIdentityRules.NationalPhone("+90" + n).Should().Be("0" + n);
    }

    private static string BumpLast(string digits)
        => digits[..^1] + (char)('0' + (digits[^1] - '0' + 1) % 10);
}
