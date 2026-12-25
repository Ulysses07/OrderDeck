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

    /// <summary>Ana alan adındaki <c>handle /ret/*</c> bloğunun gövdesi.</summary>
    private static string MainHandle()
    {
        var m = Regex.Match(Block("orderdeckapp.com"), @"handle /ret/\* \{([^}]*)\}");
        m.Success.Should().BeTrue("ana alan adı /ret/* yolunu ayrıca ele almalı, yoksa istek statik siteye düşer");
        return m.Groups[1].Value;
    }

    [Fact]
    public void Ana_alan_adi_ret_yolunu_sunucuya_iletir()
        => MainHandle().Should().Contain("reverse_proxy license-server:8080");

    /// <summary>
    /// Telefon şemasız bağlantıya <c>http://</c> ekler. O istek sitenin
    /// route'larına değil Caddy'nin otomatik https yönlendirme sunucusuna düşer;
    /// o sunucu sitenin günlük ayarının kopyasıyla yazar ama handle'daki
    /// <c>log_skip</c>'e hiç uğramaz. Kod günlüğe yine girmesin diye günlük
    /// kodlayıcısı <c>/ret/</c> yolunu maskeler — iki host'ta da.
    /// </summary>
    [Theory]
    [InlineData("orderdeckapp.com")]
    [InlineData("license.orderdeckapp.com")]
    public void Ret_kodu_yonlendirme_isteginin_gunlugunde_de_maskeli(string site)
        => Block(site).Should().MatchRegex(@"request>uri regexp ""[^""]*/ret/[^""]*"" ""/ret/-""");

    [Fact]
    public void Ret_yolu_iki_hostta_da_gunluk_disi()
    {
        // Ana alan adı: /facebook/callback'teki gibi handle'ın içinde.
        MainHandle().Should().MatchRegex(@"(?m)^\s*log_skip\s*$");

        // Lisans host'u: /ret/* yolunu kapsayan bir eşleştirici ve onun log_skip'i.
        var license = Block("license.orderdeckapp.com");
        var matcher = Regex.Match(license, @"(?m)^\s*@(\w+) path [^\n]*/ret/\*");
        matcher.Success.Should().BeTrue("lisans host'unda /ret/* için eşleştirici olmalı");
        license.Should().Contain($"log_skip @{matcher.Groups[1].Value}");
    }
}
