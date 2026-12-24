using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Html.Dom;
using FluentAssertions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Email;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit.Abstractions;

namespace OrderDeck.LicenseServer.Tests.Integration;

/// <summary>
/// Parola sıfırlama, abonelikten çıkma ve e-posta doğrulama e-postalarındaki bağlantılar <c>App:PublicBaseUrl</c>'den
/// üretiliyor; üretimde bu ana alan adı (<c>deploy/docker-compose.yml</c>). Ana alan adının Caddy bloğu yalnız açıkça
/// ilettiği yolları sunucuya gönderir, gerisi statik siteye düşer: bu yollar iletilmediği için üç bağlantı da 404 veriyordu.
/// <para>Bağlantılar gerçek e-postalardan alınır (taban adres compose'tan) ve tarayıcının yaptığı, izlenen
/// <c>deploy/Caddyfile</c>'ı compose'taki Caddy imajında çalıştıran <see cref="CaddyWriteGate"/> üzerinden yapılır:
/// bağlantı açılır, sayfanın yüklediği her stil ve betik ana alan adının CSP'sine göre denetlenip aynı yoldan istenir,
/// form kendi adresine gönderilir. Arkadaki sunucu Kestrel'de koşan güncel ağaçtır (InMemory veritabanı). Sonda Caddy'nin
/// erişim günlüğünde hiçbir token'ın, Referer başlığı dahil, geçmediği okunur.</para>
/// </summary>
[Trait("Category", "Testcontainers")]
public sealed class EmailLinkRoutingTests(ITestOutputHelper output)
{
    private const string AccessLog = "/var/log/caddy/web-access.log";

    [Fact]
    public async Task Eposta_baglantilari_ana_alan_adinda_acilir_formlari_calisir_tokenlari_gunluge_dusmez()
    {
        var baseUrl = PublicBaseUrl();
        new Uri(baseUrl).Host.Should().Be(CaddyWriteGate.SiteHost, "bağlantılar üretimde ana alan adından çıkıyor; sınanan blok o");
        await using var factory = new LinkFactory(baseUrl);
        factory.UseKestrel(0);
        using var server = factory.CreateClient();
        await using var gate = await CaddyWriteGate.StartAsync();
        gate.Target = server.BaseAddress;
        using var site = gate.CreateClient(CaddyWriteGate.SiteHost);
        var email = $"baglanti-{Guid.NewGuid():N}@example.test";

        // Doğrulama (WPF'in kayıt penceresi). Doğrulanmamış adrese parola sıfırlama e-postası gitmez.
        var confirm = await LinkFromNextEmailAsync(factory, email, async () =>
        {
            (await server.PostAsJsonAsync("/api/v1/auth/register",
                new { email, name = "Bağlantı", password = NewCredential("pw") })).EnsureSuccessStatusCode();
        });
        using var confirmed = await site.GetAsync(confirm.PathAndQuery);
        confirmed.StatusCode.Should().Be(HttpStatusCode.OK, "doğrulama bağlantısı ana alan adında sunucuya ulaşmalı");
        JsonDocument.Parse(await confirmed.Content.ReadAsStringAsync()).RootElement.GetProperty("ok").GetBoolean()
            .Should().BeTrue();

        // Parola sıfırlama: sayfa, stili ve form gönderimi.
        var reset = await LinkFromNextEmailAsync(factory, email, async () =>
        {
            (await server.PostAsJsonAsync("/api/v1/auth/password-reset-request", new { email })).EnsureSuccessStatusCode();
        });
        var newPassword = NewCredential("pw");
        (await OpenAndSubmitAsync(gate, site, reset,
                new() { ["Input.NewPassword"] = newPassword, ["Input.ConfirmPassword"] = newPassword }))
            .Should().Contain("başarıyla güncellendi");
        (await server.PostAsJsonAsync("/api/v1/auth/login", new { email, password = newPassword }))
            .StatusCode.Should().Be(HttpStatusCode.OK, "yeni parola geçerli olmalı");

        // Abonelikten çıkma: lisans bildirimi (yenileme hatırlatmaları da aynı altbilgiyi taşır).
        var customerId = await QueryAsync(factory, db => db.Customers.Where(c => c.Email == email).Select(c => c.Id).SingleAsync());
        var unsubscribe = await LinkFromNextEmailAsync(factory, email, async () =>
        {
            using var scope = factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AdminActionEmailService>().NotifyLicenseIssuedAsync(
                customerId, NewCredential("OD"), "monthly", DateTimeOffset.UtcNow.AddDays(30));
        });
        (await OpenAndSubmitAsync(gate, site, unsubscribe, new())).Should().Contain("Aboneliğiniz durduruldu");
        (await QueryAsync(factory, db => db.Customers.Where(c => c.Id == customerId).Select(c => c.Unsubscribed).SingleAsync()))
            .Should().BeTrue();

        // Sınır: statik site ve API'nin geri kalanı ana alan adında sunucuya gitmez.
        var hits = gate.Hits.Count;
        await site.GetAsync("/");
        await site.PostAsync("/api/v1/auth/login", JsonContent.Create(new { }));
        gate.Hits.Count.Should().Be(hits, "ana alan adı yalnız açıkça iletilen yolları sunucuya gönderir");

        // Caddy satırı yanıttan sonra yazar; son isteğin satırı görününce öncekiler de yazılmıştır.
        var log = await ReadAccessLogAsync(gate, "/api/v1/auth/login");
        log.Should().Contain("/lib/bootstrap/", "stil isteği günlüğe düşer: günlük gerçekten yazılıyor");
        foreach (var secret in new[] { confirm.Segments[^1], Token(reset), Token(unsubscribe) })
            log.Should().NotContain(secret, "token erişim günlüğüne (Referer dahil) düşmemeli");
        log.Should().NotContain("/password-reset").And.NotContain("/unsubscribe").And.NotContain("/confirm-email/");
    }

    /// <summary>
    /// Tarayıcının yaptığı: bağlantıyı ana alan adından açar; sayfanın yüklediği her stil ve betik ana alan adının
    /// CSP'sine uymalı ve aynı yoldan sunucudan gelmeli (Referer'da token'lı adresle). Form, sayfanın verdiği antiforgery
    /// çereziyle kendi adresine gider; gönderimin cevabı döner.
    /// </summary>
    private async Task<string> OpenAndSubmitAsync(CaddyWriteGate gate, HttpClient site, Uri link, Dictionary<string, string> fill)
    {
        using var page = await site.GetAsync(link.PathAndQuery);
        page.StatusCode.Should().Be(HttpStatusCode.OK, $"{link.AbsolutePath} ana alan adında açılmalı");
        var csp = Csp(page);
        var html = await page.Content.ReadAsStringAsync();
        var document = await BrowsingContext.New(Configuration.Default).OpenAsync(r => r.Content(html).Address(link));

        if (document.QuerySelectorAll("[style], style").Length > 0)
            Sources(csp, "style-src").Should().Contain("'unsafe-inline'", "sayfada satır içi stil var");
        if (document.QuerySelectorAll("script:not([src])").Length > 0)
            Sources(csp, "script-src").Should().Contain("'unsafe-inline'", "sayfada satır içi betik var");

        var assets = document.QuerySelectorAll("link[rel~='stylesheet']").OfType<IHtmlLinkElement>()
            .Select(l => (Href: l.Href!, Directive: "style-src", Type: "text/css"))
            .Concat(document.QuerySelectorAll("script[src]").OfType<IHtmlScriptElement>()
                .Select(s => (Href: s.Source!, Directive: "script-src", Type: "text/javascript")));
        foreach (var (href, directive, type) in assets)
        {
            var asset = new Uri(href);
            asset.Host.Should().Be(CaddyWriteGate.SiteHost, $"{href}: ana alan adının CSP'si dış kaynağa izin vermiyor");
            Sources(csp, directive).Should().Contain("'self'");
            var before = gate.Hits.Count;
            using var request = new HttpRequestMessage(HttpMethod.Get, asset.PathAndQuery);
            request.Headers.Referrer = link;
            using var response = await site.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"{asset.AbsolutePath} ana alan adında açılmalı");
            (response.Content.Headers.ContentType?.MediaType).Should().Be(type);
            gate.Hits.Count.Should().Be(before + 1, $"{asset.AbsolutePath} statik siteden değil sunucudan gelmeli");
            output.WriteLine($"{link.AbsolutePath}: {asset.AbsolutePath} {(int)response.StatusCode} {type}");
        }

        var form = document.Forms.Should().ContainSingle().Subject;
        form.Method.Should().BeEquivalentTo("post");
        var action = form.GetAttribute("action");
        var target = string.IsNullOrEmpty(action) ? link : new Uri(link, action);
        target.Host.Should().Be(CaddyWriteGate.SiteHost, "form kendi alan adına gitmeli (form-action 'self')");
        if (csp.TryGetValue("form-action", out var formAction)) formAction.Should().Contain("'self'");

        var fields = form.Elements.OfType<IHtmlInputElement>().Where(i => !string.IsNullOrEmpty(i.Name))
            .ToDictionary(i => i.Name!, i => i.Value);
        foreach (var (name, value) in fill) fields[name] = value;
        using var post = new HttpRequestMessage(HttpMethod.Post, target.PathAndQuery) { Content = new FormUrlEncodedContent(fields) };
        if (page.Headers.TryGetValues("Set-Cookie", out var cookies))
            post.Headers.Add("Cookie", string.Join("; ", cookies.Select(c => c.Split(';')[0])));
        using var sent = await site.SendAsync(post);
        sent.StatusCode.Should().Be(HttpStatusCode.OK, $"{target.AbsolutePath} formu ana alan adında sunucuya ulaşmalı");
        return await sent.Content.ReadAsStringAsync();
    }

    /// <summary>Gönderimi tetikler; bu adrese giden yeni e-postadaki, taban adresle başlayan tek bağlantıyı döner.</summary>
    private static async Task<Uri> LinkFromNextEmailAsync(LinkFactory factory, string email, Func<Task> send)
    {
        var before = factory.Email.Sent.Where(m => m.ToEmail == email).ToList();
        await send();
        var mail = factory.Email.Sent.Where(m => m.ToEmail == email).Except(before).Should().ContainSingle().Subject;
        var link = Regex.Matches(mail.PlainBody, @"https?://\S+").Select(m => m.Value)
            .Where(u => u.StartsWith(factory.PublicBaseUrl + "/", StringComparison.Ordinal))
            .Should().ContainSingle($"\"{mail.Subject}\" e-postasında taban adresten tek bağlantı olmalı").Subject;
        return new Uri(link);
    }

    /// <summary>Caddy satırı yanıttan sonra yazar: son isteğin satırı görünene kadar okur.</summary>
    private static async Task<string> ReadAccessLogAsync(CaddyWriteGate gate, string lastRequest)
    {
        var log = "";
        for (var attempt = 0; attempt < 100 && !log.Contains(lastRequest, StringComparison.Ordinal); attempt++)
        {
            if (attempt > 0) await Task.Delay(100);
            log = await gate.ReadFileAsync(AccessLog);
        }
        log.Should().Contain(lastRequest, "son isteğin günlük satırı 10 sn içinde yazılmalı");
        return log;
    }

    private static Dictionary<string, string[]> Csp(HttpResponseMessage response)
    {
        response.Headers.TryGetValues("Content-Security-Policy", out var values).Should().BeTrue("ana alan adı her yanıta CSP koyar");
        return values!.Single().Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToDictionary(p => p[0].ToLowerInvariant(), p => p[1..]);
    }

    /// <summary>Getirme yönergesinin kaynakları; yönerge yoksa <c>default-src</c> geçerli.</summary>
    private static string[] Sources(Dictionary<string, string[]> csp, string directive) =>
        csp.TryGetValue(directive, out var sources) ? sources : csp.GetValueOrDefault("default-src", []);

    private static string Token(Uri link)
    {
        var token = QueryHelpers.ParseQuery(link.Query)["token"].ToString();
        token.Should().NotBeEmpty($"{link.AbsolutePath} bağlantısı token taşımalı");
        return token;
    }

    private static async Task<T> QueryAsync<T>(ApiFactory factory, Func<LicenseDbContext, Task<T>> query)
    {
        using var scope = factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    /// <summary>Repo herkese açık: kimlik bilgisi her koşuda üretilir.</summary>
    private static string NewCredential(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    /// <summary>Üretimin taban adresi: compose'taki license-server ortamı (appsettings'i ezer).</summary>
    private static string PublicBaseUrl()
    {
        var compose = File.ReadAllText(FindRepoFile("deploy/docker-compose.yml"));
        var match = Regex.Match(compose, "^\\s+App__PublicBaseUrl:\\s*\"(?<url>[^\"]+)\"\\s*$", RegexOptions.Multiline);
        match.Success.Should().BeTrue("deploy/docker-compose.yml'de App__PublicBaseUrl satırı olmalı");
        return match.Groups["url"].Value.TrimEnd('/');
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

    /// <summary>Bağlantıları üretimin taban adresiyle üreten sunucu.</summary>
    private sealed class LinkFactory(string publicBaseUrl) : ApiFactory
    {
        public string PublicBaseUrl { get; } = publicBaseUrl;

        protected override IDictionary<string, string?> ExtraConfig => new Dictionary<string, string?>
        {
            ["App:PublicBaseUrl"] = PublicBaseUrl,
        };
    }
}
