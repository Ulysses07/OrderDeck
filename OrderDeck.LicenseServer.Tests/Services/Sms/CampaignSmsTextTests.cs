using FluentAssertions;
using Microsoft.Extensions.Configuration;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sms;

/// <summary>
/// Ticari kampanya SMS metninin tek girişi (m.8 içerik tasarımı): ibare,
/// gövde, kimlik satırı, ret satırı. Önizleme ve segment hesabı giden metinle
/// ayrışmamalı.
/// </summary>
public sealed class CampaignSmsTextTests
{
    private static CampaignSmsText Text()
        => new(new SmsOptOutLinks(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["App:PublicBaseUrl"] = "https://test.local" })
            .Build()));

    private static CampaignSmsParts Parts(string body, string? identityLine = null)
        => new(CampaignSmsText.NatureLabel, body, identityLine ?? SmsSenderIdentitySeed.NewLine());

    [Fact]
    public void Bicim_ibare_govde_kimlik_ret()
    {
        var line = SmsSenderIdentitySeed.NewLine();
        var code = SmsOptOutLinks.NewCode();

        Text().Compose(Parts("Yeni ürünler yayında", line), code).Value
            .Should().Be($"Kampanya: Yeni ürünler yayında\n{line}\nRet: test.local/ret/{code}");
    }

    [Fact]
    public void Gsm7_govde_gsm7_kalir()
    {
        var input = new SenderIdentityInput("esnaf", null, $"{TestTaxIds.NewLetters(6)} ğış{TestTaxIds.NewLetters(4)}",
            TestTaxIds.NewVkn(), TestPhone.NewE164());
        SmsSenderIdentityRules.Validate(input, out var values).Should().BeNull();

        var text = Text().Compose(Parts("Yeni urunler yayinda", SmsSenderIdentityRules.SmsLine(values!)),
            SmsOptOutLinks.NewCode()).Value;

        SmsSegmentCalculator.Calculate(text).Encoding.Should().Be(SmsSegmentCalculator.Encoding.Gsm7);
    }

    [Theory]
    [InlineData('a')]
    [InlineData('ş')]
    public void Segment_giden_metinle_ayni(char fill)
    {
        var sut = Text();
        var line = SmsSenderIdentitySeed.NewLine();

        for (var length = 0; length <= 400; length++)
        {
            var parts = Parts(new string(fill, length), line);
            var sent = sut.Compose(parts, SmsOptOutLinks.NewCode()).Value;

            sut.SegmentsFor(parts).Should().Be(SmsSegmentCalculator.Segments(sent), "gövde uzunluğu {0}", length);
        }
    }

    [Fact]
    public void Preview_giden_metinle_ayni_uzunlukta()
    {
        var sut = Text();
        var parts = Parts("Yeni ürünler yayında");

        sut.Preview(parts).Length.Should().Be(sut.Compose(parts, SmsOptOutLinks.NewCode()).Value.Length);
    }

    [Theory]
    [InlineData('a')]
    [InlineData('ş')]
    public void Kimliksiz_segment_ibare_govde_ve_ret_satirini_sayar(char fill)
    {
        var sut = Text();

        for (var length = 0; length <= 400; length++)
        {
            var body = new string(fill, length);
            var expected = $"Kampanya: {body}\nRet: test.local/ret/{SmsOptOutLinks.NewCode()}";

            sut.SegmentsWithoutIdentity(body).Should().Be(
                SmsSegmentCalculator.Segments(expected), "gövde uzunluğu {0}", length);
        }
    }

    [Theory]
    [InlineData("", "kimlik")]
    [InlineData(" ", "kimlik")]
    [InlineData("Kampanya", "")]
    [InlineData("Kampanya", " ")]
    public void Compose_bos_ibare_ya_da_kimlik_reddedilir(string natureLabel, string identityLine)
    {
        var act = () => Text().Compose(
            new CampaignSmsParts(natureLabel, "Merhaba", identityLine), SmsOptOutLinks.NewCode());

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(null, "kimlik")]
    [InlineData("", "kimlik")]
    [InlineData("Kampanya", null)]
    [InlineData("Kampanya", "")]
    public void PartsOf_kopya_bossa_null(string? natureLabel, string? identityLine)
        => CampaignSmsText.PartsOf(new SmsCampaign
        {
            MessageBody = "Merhaba",
            NatureLabel = natureLabel,
            SenderIdentityLine = identityLine,
        }).Should().BeNull();

    [Fact]
    public void PartsOf_kopyalar_doluysa_parcalar_kampanyadan()
    {
        var line = SmsSenderIdentitySeed.NewLine();
        var campaign = new SmsCampaign
        {
            MessageBody = "Merhaba",
            NatureLabel = CampaignSmsText.NatureLabel,
            SenderIdentityLine = line,
        };

        CampaignSmsText.PartsOf(campaign).Should().Be(new CampaignSmsParts("Kampanya", "Merhaba", line));
    }
}
