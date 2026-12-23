using FluentAssertions;
using OrderDeck.LicenseServer.Services.IntakeForm;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.IntakeForm;

/// <summary>
/// Kayıt formunun Kurumsal tarafındaki VKN/TCKN alanı (spec §6): 10 hane şirket (VKN,
/// kontrol hanesi), 11 hane şahıs şirketi (sahibinin TC kimlik nosu,
/// <see cref="TcknValidator"/>). Geçerli numaralar her koşuda üretilir
/// (<see cref="TestVkn"/>, <see cref="TestTckn"/>), geçersizler üretilen bir değerden
/// türetilir: depoya numara şekilli dize girmez.
/// </summary>
public class VknValidatorTests
{
    // TestVkn'in üretimi doğrulayıcıyla tutarlı kalmalı: başka testler (form, senkron,
    // Dönem Raporu) üretilen değerin GEÇERLİ olduğunu varsayıyor. Algoritmanın kendisi
    // depo dışında doğrulandı; iki dalı aşağıda elle hesaplanmış kontrol haneleriyle bağlı.
    [Fact]
    public void Uretilen_gecerli_VKN_kabul_edilir()
    {
        for (var i = 0; i < 200; i++)
            VknValidator.Validate(TestVkn.NewValid()).Should().BeNull();
    }

    // VKN 0 ile başlayabilir (TCKN'nin tersine): baştaki sıfır ne kontrol hanesini ne
    // biçim ölçütünü bozar.
    [Fact]
    public void Sifirla_baslayan_gecerli_VKN_kabul_edilir()
    {
        var vkn = TestVkn.StartingWithZero();

        vkn.Should().StartWith("0").And.HaveLength(10);
        VknValidator.Validate(vkn).Should().BeNull();
        VknValidator.IsWellFormed(vkn).Should().BeTrue();
    }

    [Fact]
    public void Kontrol_hanesi_tutmayan_VKN_reddedilir()
        => VknValidator.Validate(TestVkn.WithWrongCheckDigit()).Should().Be(VknValidator.VknInvalidMessage);

    // Sıra prototipin taxNoError'u: boş → rakam → uzunluk. İç boşluk silinmez, "yalnız
    // rakam" iletisine gider. Tam genişlik rakamlar char.IsDigit'ten geçerdi; ölçüt ASCII
    // rakamdır. 9 ve 12 rakam her koşuda üretilir.
    public static TheoryData<string, string> FormatCases => new()
    {
        { "", VknValidator.RequiredMessage },
        { "   ", VknValidator.RequiredMessage },
        { "12345 6789", VknValidator.DigitsMessage },
        { FullWidth(TestVkn.NewValid()), VknValidator.DigitsMessage },
        { TestPhone.Digits(9), VknValidator.LengthMessage },
        { TestPhone.Digits(12), VknValidator.LengthMessage },
    };

    [Theory]
    [MemberData(nameof(FormatCases))]
    public void Bicim_iletileri(string input, string expected)
        => VknValidator.Validate(input).Should().Be(expected);

    // 11 hane şahıs şirketidir: sahibinin TC kimlik nosu bugünkü TcknValidator kuralıyla
    // denetlenir; iletiler Kurumsal tarafın sözüyle ("TC kimlik no").
    [Fact]
    public void On_bir_hane_TCKN_kuraliyla_denetlenir()
    {
        var tckn = TestTckn.NewValid();

        VknValidator.Validate(tckn).Should().BeNull();
        VknValidator.Validate("0" + TestPhone.Digits(10)).Should().Be(VknValidator.SoleLeadingZeroMessage);
        VknValidator.Validate(WithLastDigitPlusOne(tckn)).Should().Be(VknValidator.SoleInvalidMessage);
    }

    // i. hane = i: her konumda t = 9 ve t·2^(9−i) 9'a bölünür, "x = 9" dalı çalışır
    // (toplam 81, kontrol hanesi 9). i. hane = i + 1: her konumda t = 0, x 0 kalır
    // (toplam 0, kontrol hanesi 0). Kontrol haneleri elle hesaplandı: TestVkn ile
    // doğrulayıcının ortak bir hatası (ör. "t ≠ 0" koşulunun düşmesi) iki deseni
    // birlikte tutturamaz.
    [Fact]
    public void Kontrol_hanesinin_t_sifir_ve_dokuz_dallari()
    {
        var nineBranch = TestVkn.FromFirstNine(Enumerable.Range(0, 9).ToArray());
        var zeroBranch = TestVkn.FromFirstNine(Enumerable.Range(1, 9).ToArray());

        nineBranch.Should().EndWith("9");
        zeroBranch.Should().EndWith("0");
        VknValidator.Validate(nineBranch).Should().BeNull();
        VknValidator.Validate(zeroBranch).Should().BeNull();
        VknValidator.Validate(WithLastDigitPlusOne(nineBranch)).Should().Be(VknValidator.VknInvalidMessage);
        VknValidator.Validate(WithLastDigitPlusOne(zeroBranch)).Should().Be(VknValidator.VknInvalidMessage);
    }

    [Fact]
    public void Normalize_dis_boslugu_kirpar_bosu_null_yapar()
    {
        var vkn = TestVkn.NewValid();
        var innerSpace = vkn[..5] + " " + vkn[5..];

        VknValidator.Normalize($"  {vkn} ").Should().Be(vkn);
        VknValidator.Normalize($"\t{innerSpace} ").Should().Be(innerSpace);
        VknValidator.Normalize("   ").Should().BeNull();
        VknValidator.Normalize("").Should().BeNull();
        VknValidator.Normalize(null).Should().BeNull();
    }

    // Senkron ucunun bozukluk ölçütü (Görev 4): yalnız biçim; kontrol hanesine bakmaz,
    // rakam ölçütü Validate'inkiyle aynı (ASCII).
    public static TheoryData<string?, bool> WellFormedCases => new()
    {
        { null, true },
        { "", true },
        { TestVkn.NewValid(), true },
        { TestTckn.NewValid(), true },
        { TestVkn.WithWrongCheckDigit(), true },
        { TestPhone.Digits(9), false },
        { TestPhone.Digits(12), false },
        { "12a4567890", false },
        { FullWidth(TestVkn.NewValid()), false },
    };

    [Theory]
    [MemberData(nameof(WellFormedCases))]
    public void IsWellFormed(string? input, bool expected)
        => VknValidator.IsWellFormed(input).Should().Be(expected);

    // İstemci aynası (Görev 3) aynı metinleri taşır; sabitler değişirse ikisi birlikte değişir.
    [Fact]
    public void Iletiler_birebir()
    {
        VknValidator.RequiredMessage.Should().Be("VKN/TCKN gerekli.");
        VknValidator.DigitsMessage.Should().Be("VKN/TCKN yalnız rakam olmalı.");
        VknValidator.LengthMessage.Should().Be(
            "VKN/TCKN şirkette 10 hane, şahıs şirketinde 11 haneli TC kimlik no olmalı.");
        VknValidator.VknInvalidMessage.Should().Be(
            "Vergi numarası geçersiz görünüyor. Vergi levhanızdaki numarayı kontrol edin.");
        VknValidator.SoleLeadingZeroMessage.Should().Be("TC kimlik no 0 ile başlayamaz.");
        VknValidator.SoleInvalidMessage.Should().Be("TC kimlik no geçersiz. Kimliğindeki numarayı kontrol et.");
    }

    /// <summary>Son hanesi bir artırılmış (mod 10) kopya: kontrol hanesi artık tutmaz,
    /// öteki haneler aynı kalır.</summary>
    private static string WithLastDigitPlusOne(string number)
        => number[..^1] + (char)('0' + (number[^1] - '0' + 1) % 10);

    /// <summary>ASCII rakamları tam genişlik karşılıklarına (U+FF10–U+FF19) çevirir.</summary>
    private static string FullWidth(string digits)
        => string.Concat(digits.Select(c => (char)('\uFF10' + (c - '0'))));
}
