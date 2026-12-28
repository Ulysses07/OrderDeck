using System.Text.RegularExpressions;
using FluentAssertions;

namespace OrderDeck.LicenseServer.Tests.Integration;

/// <summary>
/// URL'sinde sır taşıyan yollar (R9-OPS01) iki alan adında da erişim günlüğünün dışında kalmalı. E-postalardaki
/// bağlantılar ana alan adını kullanır, ama eski bağlantılar ve elle girilen adres lisans alan adına da düşer;
/// abonelikten çıkma belirteci süresizdir. Docker istemeyen metin denetimi; davranışın kendisini
/// <see cref="EmailLinkRoutingTests"/> gerçek Caddy ile sınar.
/// </summary>
public sealed class CaddyfileSecretUrlTests
{
    private static readonly string[] TokenPaths = ["/password-reset*", "/unsubscribe*", "/api/v1/auth/confirm-email/*"];

    [Theory]
    [InlineData("license.orderdeckapp.com")]
    [InlineData("orderdeckapp.com")]
    public void Belirtecli_yollar_erisim_gunlugunden_cikar(string host)
    {
        var body = SiteBlock(host);

        var matcher = Regex.Match(body, @"^\s*@secret_urls path (?<paths>[^\n]+)$", RegexOptions.Multiline);
        matcher.Success.Should().BeTrue($"{host} bloğunda @secret_urls eşleştiricisi olmalı");
        var paths = matcher.Groups["paths"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        paths.Should().Contain(TokenPaths, $"{host} bloğunda belirteçli yollar günlükten çıkmalı");
        body.Should().MatchRegex(@"(?m)^\s*log_skip @secret_urls\s*$", $"{host} bloğunda eşleştirici log_skip'e bağlı olmalı");
    }

    private static string SiteBlock(string host)
    {
        var text = File.ReadAllText(FindRepoFile("deploy/Caddyfile")).Replace("\r\n", "\n");
        var block = Regex.Match(text, $@"^{Regex.Escape(host)} \{{\n(?<body>.*?)^\}}\n",
            RegexOptions.Multiline | RegexOptions.Singleline);
        block.Success.Should().BeTrue($"Caddyfile'da {host} bloğu olmalı");
        return block.Groups["body"].Value;
    }

    private static string FindRepoFile(string relativePath)
    {
        var parts = relativePath.Split('/');
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, Path.Combine(parts));
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"{relativePath} bulunamadı ({AppContext.BaseDirectory} klasöründen yukarı arandı).");
    }
}
