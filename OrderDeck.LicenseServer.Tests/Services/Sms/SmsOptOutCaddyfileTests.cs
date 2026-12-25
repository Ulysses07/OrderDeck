using System.Text.RegularExpressions;
using FluentAssertions;
using OrderDeck.LicenseServer.Tests.Data;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sms;

/// <summary>
/// SMS'teki ret bağlantısı ana alan adını (orderdeckapp.com) gösterir; ana
/// alan adı bloğu yalnız açıkça adı geçen yolları sunucuya iletir, gerisi
/// statik siteye gider (24.12'deki e-posta bağlantısı 404'ünün nedeni). URL'deki
/// kod bir sırdır: iki host'ta da erişim günlüğüne yazılmaz.
/// </summary>
public sealed class SmsOptOutCaddyfileTests
{
    private static readonly string Caddyfile =
        File.ReadAllText(OperatorScopePreflight.FindRepoFile("deploy/Caddyfile"));

    /// <summary>Sütun 0'da açılan site bloğunun gövdesi, sütun 0'daki
    /// kapanışa kadar.</summary>
    private static string Block(string site)
    {
        var m = Regex.Match(Caddyfile, $@"(?ms)^{Regex.Escape(site)} \{{\r?\n(.*?)^\}}");
        m.Success.Should().BeTrue($"Caddyfile'da '{site}' bloğu olmalı");
        return m.Groups[1].Value;
    }

    [Fact]
    public void Ana_alan_adi_ret_yolunu_sunucuya_iletir()
        => Block("orderdeckapp.com").Should().MatchRegex(
            @"handle /ret/\* \{\s*reverse_proxy license-server:8080\s*\}");

    [Fact]
    public void Ret_yolu_iki_hostta_da_gunluk_disi()
    {
        var main = Block("orderdeckapp.com");
        main.Should().MatchRegex(@"@sms_optout path /ret/\*");
        main.Should().Contain("log_skip @sms_optout");

        Regex.Match(Block("license.orderdeckapp.com"), @"(?m)^\s*@secret_urls path (.*)$")
            .Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Should().Contain("/ret/*");
    }
}
