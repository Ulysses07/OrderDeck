using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Y04: <c>GET /api/panel/access</c> oturumun kendi bölüm listesini yalnız doğrulamanın bu istekte okuduğu
/// erişimden üretir. Hedef eleman parametresi yoktur; yanıt önbelleğe alınmaz.
/// </summary>
public sealed class PanelAccessControllerTests : IClassFixture<PanelAccessControllerTests.Factory>
{
    private const string Min = "3.4.0";

    private readonly Factory _factory;
    public PanelAccessControllerTests(Factory factory) => _factory = factory;

    /// <summary>Kutucuklu lisansın sürüm eşiği ayarlı fabrika; sürüm başlığı her istekte açıkça gönderilir.</summary>
    public sealed class Factory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { ["OperatorPanel:MinClientVersion"] = Min };
    }

    private sealed record AccessBody(
        bool IsOwner, Guid CustomerId, Guid? OperatorId, Guid? LicenseId, string[] Permissions);

    private sealed record LoginBody(string Token, string RefreshToken, Guid OperatorId);

    private sealed record Credential(Guid Id, string Email, string Password);

    [Fact]
    public async Task Erisim_YalnizKendiSecimi_Onbelleksiz()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var enabled = await AddLicenseAsync(customerId, sectionsEnabled: true);
        var other = await AddLicenseAsync(customerId, sectionsEnabled: false);

        var catalogStock = await AddOperatorAsync(enabled, OperatorRoles.Staff, (int)(PanelSection.Catalog | PanelSection.Stock));
        var everything = await AddOperatorAsync(enabled, OperatorRoles.Staff, (int)PanelSection.All);
        var none = await AddOperatorAsync(enabled, OperatorRoles.Staff, 0);
        var legacyNull = await AddOperatorAsync(other, OperatorRoles.Staff, null);
        var stockRole = await AddOperatorAsync(enabled, OperatorRoles.Stock, (int)PanelSection.Orders);

        // Sahip: bağsız, dokuz anahtar sabit sırayla.
        var ownerAccess = await ReadAccessAsync(owner, null);
        ownerAccess.Should().BeEquivalentTo(new AccessBody(true, customerId, null, null,
        [
            "payments", "orders", "catalog", "stock", "customers",
            "whatsapp", "announcements", "reports", "returns",
        ]), o => o.WithStrictOrdering());

        // Eleman: yalnız kendi bağı ve seçimi; başka elemanın kimliği sorguya eklense de yok sayılır.
        var login = await LoginAsync(catalogStock);
        var mine = await ReadAccessAsync(Bearer(login.Token), $"?operatorId={everything.Id}");
        mine.Should().BeEquivalentTo(
            new AccessBody(false, customerId, catalogStock.Id, enabled, ["catalog", "stock"]),
            o => o.WithStrictOrdering());

        // Boş seçim de seçimdir: 200 ve boş dizi, yanıt biçimi aynı.
        var zero = await LoginAsync(none);
        var zeroClient = Bearer(zero.Token);
        (await ReadAccessAsync(zeroClient, null)).Should().BeEquivalentTo(
            new AccessBody(false, customerId, none.Id, enabled, []));

        // Eski imajın bıraktığı null maske hiçbir bölüm açmaz.
        var legacy = await LoginAsync(legacyNull);
        (await ReadAccessAsync(Bearer(legacy.Token), null)).Should().BeEquivalentTo(
            new AccessBody(false, customerId, legacyNull.Id, other, []));

        // Rol sonucu belirlemez; stok rolü de kendi listesini okuyabilir.
        var stock = await LoginAsync(stockRole);
        (await ReadAccessAsync(Bearer(stock.Token), null)).Should().BeEquivalentTo(
            new AccessBody(false, customerId, stockRole.Id, enabled, ["orders"]));

        // Güncel panelde sıfır seçimle yenileme ve çıkış sürer.
        using (var refresh = Post("/api/v1/auth/operator-refresh", new { refreshToken = zero.RefreshToken }))
        {
            var resp = await _factory.CreateClient().SendAsync(refresh);
            resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
            var rotated = (await resp.Content.ReadFromJsonAsync<LoginBody>())!;
            (await ReadAccessAsync(Bearer(rotated.Token), null)).Permissions.Should().BeEmpty();
            using var logout = Post("/api/v1/auth/operator-logout", new { refreshToken = rotated.RefreshToken });
            (await _factory.CreateClient().SendAsync(logout)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        // Anonim istek kimlik ister.
        using (var anonymous = Get(null))
            (await _factory.CreateClient().SendAsync(anonymous)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ---- yardımcılar ----

    private static HttpRequestMessage Get(string? query)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/panel/access" + query);
        request.Headers.TryAddWithoutValidation(OperatorPanelVersion.Header, Min).Should().BeTrue();
        return request;
    }

    private static HttpRequestMessage Post(string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation(OperatorPanelVersion.Header, Min).Should().BeTrue();
        return request;
    }

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>200, <c>no-store</c> ve sözleşmedeki camelCase alan adlarıyla okur.</summary>
    private static async Task<AccessBody> ReadAccessAsync(HttpClient client, string? query)
    {
        using var request = Get(query);
        var resp = await client.SendAsync(request);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        resp.Headers.CacheControl.Should().NotBeNull("erişim yanıtı önbelleğe alınmamalı");
        resp.Headers.CacheControl!.NoStore.Should().BeTrue();

        using var doc = JsonDocument.Parse(raw);
        doc.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            ["isOwner", "customerId", "operatorId", "licenseId", "permissions"]);
        return JsonSerializer.Deserialize<AccessBody>(raw, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private async Task<LoginBody> LoginAsync(Credential who)
    {
        using var request = Post("/api/v1/auth/operator-login", new { email = who.Email, password = who.Password });
        var resp = await _factory.CreateClient().SendAsync(request);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<LoginBody>())!;
    }

    private async Task<Guid> AddLicenseAsync(Guid customerId, bool sectionsEnabled)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId,
            LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = now, ExpiresAt = now.AddDays(30),
            OperatorSectionsEnabledAt = sectionsEnabled ? now : null,
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    private async Task<Credential> AddOperatorAsync(Guid licenseId, string role, int? mask)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
        var credential = new Credential(Guid.NewGuid(), $"{Guid.NewGuid():N}@example.test", $"pwd-{Guid.NewGuid():N}");
        db.OperatorUsers.Add(new OperatorUser
        {
            Id = credential.Id, LicenseId = licenseId, Email = credential.Email,
            Name = Guid.NewGuid().ToString("N"), PasswordHash = hasher.Hash(credential.Password),
            Role = role, SectionMask = mask, CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return credential;
    }
}
