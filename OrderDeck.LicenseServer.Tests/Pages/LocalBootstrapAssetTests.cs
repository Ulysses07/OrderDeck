using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Pages;

/// <summary>
/// Razor sayfaları Bootstrap'ı sunucunun kendi kopyasından yükler (<c>wwwroot/lib/bootstrap</c>: .NET SDK'nın Razor Pages
/// şablonundaki Bootstrap 5.3.3, resmî dağıtımla bayt bayt aynı). Eskiden cdn.jsdelivr.net'ten geliyordu: herkese açık parola
/// sıfırlama ve abonelikten çıkma sayfalarını açan her ziyaretçinin IP adresi ve tarayıcı bilgisi yurt dışındaki bir CDN'e
/// gidiyordu. Gizlilik politikası (Bölüm 1.5) böyle bir akış saymıyor; sayfalardan biri yeniden dış kaynak yüklerse bu
/// testler kırmızı yanar.
/// </summary>
public sealed class LocalBootstrapAssetTests : IClassFixture<ApiFactory>
{
    private const string CssPath = "/lib/bootstrap/css/bootstrap.min.css";
    private const string JsPath = "/lib/bootstrap/js/bootstrap.bundle.min.js";

    private readonly ApiFactory _factory;
    public LocalBootstrapAssetTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Parola_sifirlama_sayfasi_bootstrapi_kendi_kopyasindan_yukler()
    {
        var client = _factory.CreateClient();
        var html = await GetPageAsync(client, $"/password-reset?token={Guid.NewGuid()}");

        await AssertLocalBootstrapAsync(client, html, expectScript: false);
    }

    [Fact]
    public async Task Abonelikten_cikma_sayfasi_bootstrapi_kendi_kopyasindan_yukler()
    {
        var client = _factory.CreateClient();
        var html = await GetPageAsync(client, $"/unsubscribe?token={Guid.NewGuid():N}");

        await AssertLocalBootstrapAsync(client, html, expectScript: false);
    }

    [Fact]
    public async Task Yonetim_giris_sayfasi_bootstrapi_kendi_kopyasindan_yukler()
    {
        var client = _factory.CreateClient();
        var html = await GetPageAsync(client, "/admin/login");

        await AssertLocalBootstrapAsync(client, html, expectScript: false);
    }

    [Fact]
    public async Task Yonetim_sayfalari_stil_ve_betigi_kendi_kopyasindan_yukler()
    {
        // _AdminLayout: CSS başta, JS paketi sonda. Kimlik bilgisi her koşuda üretilir (repo herkese açık).
        var client = await _factory.CreateLoggedInAdminClientAsync($"admin-{Guid.NewGuid():N}", $"pw-{Guid.NewGuid():N}");
        var html = await GetPageAsync(client, "/admin");

        await AssertLocalBootstrapAsync(client, html, expectScript: true);
    }

    private static async Task<string> GetPageAsync(HttpClient client, string path)
    {
        var resp = await client.GetAsync(path);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{path} çizilmeli");
        return await resp.Content.ReadAsStringAsync();
    }

    private static async Task AssertLocalBootstrapAsync(HttpClient client, string html, bool expectScript)
    {
        var sources = Regex.Matches(html, "<(?:link|script)\\b[^>]*\\s(?:href|src)=\"([^\"]*)\"", RegexOptions.IgnoreCase)
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))
            .ToList();

        sources.Should().NotContain(s => s.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
                || s.StartsWith("https:", StringComparison.OrdinalIgnoreCase) || s.StartsWith("//"),
            "stil ve betik dış bir adresten yüklenmez");
        html.Should().NotContainEquivalentOf("jsdelivr");

        var css = sources.Should().ContainSingle(s => s.StartsWith(CssPath + "?v=")).Subject;
        await AssertAssetAsync(client, css, "text/css");

        if (expectScript)
        {
            var js = sources.Should().ContainSingle(s => s.StartsWith(JsPath + "?v=")).Subject;
            await AssertAssetAsync(client, js, "text/javascript");
        }
        else
        {
            sources.Should().NotContain(s => s.StartsWith(JsPath));
        }
    }

    private static async Task AssertAssetAsync(HttpClient client, string url, string mediaType)
    {
        var resp = await client.GetAsync(url);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{url} sunucudan gelmeli");
        resp.Content.Headers.ContentType!.MediaType.Should().Be(mediaType);
        var body = await resp.Content.ReadAsStringAsync();
        Regex.IsMatch(body[..Math.Min(body.Length, 300)], "Bootstrap\\s+v5\\.3\\.3")
            .Should().BeTrue($"{url} dosyanın başındaki sürüm yorumu Bootstrap v5.3.3 olmalı");
    }
}
