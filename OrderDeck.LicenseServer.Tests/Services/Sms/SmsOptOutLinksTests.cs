using FluentAssertions;
using Microsoft.Extensions.Configuration;
using OrderDeck.LicenseServer.Services.Sms;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sms;

/// <summary>
/// Ret satırının tek kurucusu. Spec §6.1: satır yalnız GSM-7 temel
/// karakterlerden oluşur, prod adresiyle 34 karakterdir, kod sabit 8
/// karakterdir ve operatörün sona yapıştırdığı ek kodu bozmaz.
/// </summary>
public sealed class SmsOptOutLinksTests
{
    private static SmsOptOutLinks Links(string baseUrl = "https://orderdeckapp.com/")
        => new(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["App:PublicBaseUrl"] = baseUrl })
            .Build());

    [Fact]
    public void Satir_prod_adresiyle_34_karakter()
    {
        var line = Links().Line("Ab3dE9xK");

        line.Should().Be("Ret: orderdeckapp.com/ret/Ab3dE9xK");
        line.Length.Should().Be(34, "satır sonuyla 35 karakter: segment hesabı bu sayıya dayanıyor");
    }

    [Theory]
    [InlineData("https://orderdeckapp.com/", "orderdeckapp.com")]
    [InlineData("https://orderdeckapp.com", "orderdeckapp.com")]
    [InlineData("http://test.local", "test.local")]
    public void Adres_semasiz_ve_sondaki_egik_cizgisiz(string baseUrl, string host)
        => Links(baseUrl).Host.Should().Be(host);

    [Fact]
    public void Govde_satir_sonu_ve_satirla_birlesir()
        => Links().Compose("Merhaba", "Ab3dE9xK")
            .Should().Be("Merhaba\nRet: orderdeckapp.com/ret/Ab3dE9xK");

    [Fact]
    public void Satir_GSM7_metni_GSM7_birakir()
    {
        var composed = Links().Compose(new string('a', 100), SmsOptOutLinks.NewCode());

        SmsSegmentCalculator.Calculate(composed).Encoding.Should().Be(
            SmsSegmentCalculator.Encoding.Gsm7,
            "tek bir Türkçe harf mesajı 160'tan 70 karaktere düşürür");
    }

    [Fact]
    public void Yeni_kod_8_karakter_base62_ve_tekrarsiz()
    {
        var codes = Enumerable.Range(0, 1000).Select(_ => SmsOptOutLinks.NewCode()).ToList();

        codes.Should().OnlyContain(c => System.Text.RegularExpressions.Regex.IsMatch(c, "^[0-9A-Za-z]{8}$"));
        codes.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("Ab3dE9xK")]
    [InlineData("Ab3dE9xKB001")]
    [InlineData("Ab3dE9xK.")]
    public void Yapisik_ek_yok_sayilir(string segment)
    {
        SmsOptOutLinks.TryParseCode(segment, out var code).Should().BeTrue();
        code.Should().Be("Ab3dE9xK");
    }

    [Theory]
    [InlineData("Ab3dE9x")]
    [InlineData("Ab3dE9x!")]
    [InlineData("Ab3dE9xş")]
    [InlineData("")]
    [InlineData(null)]
    public void Kisa_ya_da_alfabe_disi_kod_reddedilir(string? segment)
        => SmsOptOutLinks.TryParseCode(segment, out _).Should().BeFalse();

    [Theory]
    [InlineData(125, false, 1)]
    [InlineData(126, false, 2)]
    [InlineData(35, true, 1)]
    [InlineData(36, true, 2)]
    [InlineData(120, true, 3)]
    public void Segment_sinirlari(int length, bool turkish, int expected)
    {
        var body = turkish ? "ş" + new string('a', length - 1) : new string('a', length);

        Links().SegmentsFor(body).Should().Be(expected);
    }
}
