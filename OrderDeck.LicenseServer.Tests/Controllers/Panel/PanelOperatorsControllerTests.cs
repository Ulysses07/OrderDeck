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

public class PanelOperatorsControllerTests : IClassFixture<PanelOperatorsControllerTests.Factory>
{
    private const string MinPanel = "3.4.0";

    private readonly ApiFactory _factory;

    public PanelOperatorsControllerTests(Factory factory) => _factory = factory;

    /// <summary>Kutucuklu lisansın sürüm eşiği ayarlı fabrika; eleman isteklerinde başlık açıkça gönderilir.</summary>
    public sealed class Factory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { ["OperatorPanel:MinClientVersion"] = MinPanel };
    }

    /// <summary>
    /// Per-test dummy password — runtime'da Guid ile generate edilir. Hard-coded
    /// string değil, secret scanner'lar entropy üzerinden bir şey eşleyemez.
    /// Server min 8 char istiyor, Guid.ToString("N") 32 char hex.
    /// </summary>
    private static string DummyPassword() => "pwd-" + Guid.NewGuid().ToString("N");

    private sealed record OperatorDto(
        Guid Id, Guid LicenseId, string Email, string Name, string Role,
        DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, DateTimeOffset? RevokedAt,
        string[] Permissions);

    private async Task<(HttpClient client, Guid licenseId)> SeedAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        Guid licenseId;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = "LDK-OP-" + Guid.NewGuid().ToString("N"),
            CustomerId = customerId,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        };
        db.Licenses.Add(license);
        licenseId = license.Id;
        await db.SaveChangesAsync();
        return (client, licenseId);
    }

    [Fact]
    public async Task Invite_creates_staff_operator()
    {
        var (client, licenseId) = await SeedAsync();

        var resp = await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "ali@example.com",
            name = "Ali Veli",
            password = DummyPassword()
        });
        resp.StatusCode.Should().Be(HttpStatusCode.Created);

        var body = await resp.Content.ReadFromJsonAsync<OperatorDto>();
        body!.Email.Should().Be("ali@example.com");
        body.Name.Should().Be("Ali Veli");
        body.Role.Should().Be("staff");
        body.LicenseId.Should().Be(licenseId);
        body.RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task Invite_400_on_weak_password()
    {
        var (client, _) = await SeedAsync();
        var resp = await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "x@example.test", name = "X", password = Guid.NewGuid().ToString("N")[..4] // 8 karakterden kısa
        });
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Invite_409_on_duplicate_email()
    {
        var (client, _) = await SeedAsync();
        await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "dup@example.com", name = "First", password = DummyPassword()
        });
        var second = await client.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "dup@example.com", name = "Second", password = DummyPassword()
        });
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task List_returns_only_own_license_operators()
    {
        var (client1, _) = await SeedAsync();
        var (client2, _) = await SeedAsync();

        await client1.PostAsJsonAsync("/api/panel/operators", new
        { email = "first@example.test", name = "First", password = DummyPassword() });
        await client2.PostAsJsonAsync("/api/panel/operators", new
        { email = "second@example.test", name = "Second", password = DummyPassword() });

        var listResp1 = await client1.GetAsync("/api/panel/operators");
        var rows1 = await listResp1.Content.ReadFromJsonAsync<List<OperatorDto>>();
        rows1!.Should().ContainSingle(r => r.Email == "first@example.test");
        rows1.Should().NotContain(r => r.Email == "second@example.test");
    }

    [Fact]
    public async Task Delete_removes_own_operator()
    {
        var (client, _) = await SeedAsync();
        var createResp = await client.PostAsJsonAsync("/api/panel/operators", new
        { email = "del@example.test", name = "Del", password = DummyPassword() });
        var created = await createResp.Content.ReadFromJsonAsync<OperatorDto>();

        var del = await client.DeleteAsync($"/api/panel/operators/{created!.Id}");
        del.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var still = await db.OperatorUsers.AnyAsync(o => o.Id == created.Id);
        still.Should().BeFalse();
    }

    [Fact]
    public async Task Delete_404_for_other_tenant_operator()
    {
        var (client1, _) = await SeedAsync();
        var (client2, _) = await SeedAsync();

        var createResp = await client1.PostAsJsonAsync("/api/panel/operators", new
        { email = "iso@example.test", name = "I", password = DummyPassword() });
        var created = await createResp.Content.ReadFromJsonAsync<OperatorDto>();

        var del = await client2.DeleteAsync($"/api/panel/operators/{created!.Id}");
        del.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Y06: sahip hesabın bütün lisanslarındaki satırları eski alanlar ve doğru bölüm dizisiyle görür. Kullanılabilir
    /// bölümü olan eleman aynı satır kümesini yalnız <c>id, name, email, lastLoginAt</c> ile görür; başkasının rolü,
    /// lisansı veya seçimi ham JSON'a hiç girmez. Sıfır, eski null veya yalnız kurulmamış <c>returns</c> seçimiyle
    /// liste 403'tür. Başka müşterinin satırı hiçbir yanıtta yoktur.
    /// </summary>
    [Fact]
    public async Task Ekip_HamJsonBaskaUyeninYetkisiniTasimaz()
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var enabled = await AddLicenseAsync(customerId, sectionsEnabled: true);
        var legacy = await AddLicenseAsync(customerId, sectionsEnabled: false);

        var everything = await AddOperatorAsync(enabled, (int)PanelSection.All);
        var catalogStock = await AddOperatorAsync(legacy, (int)(PanelSection.Catalog | PanelSection.Stock));
        var none = await AddOperatorAsync(enabled, 0);
        var returnsOnly = await AddOperatorAsync(enabled, (int)PanelSection.Returns);
        var legacyNull = await AddOperatorAsync(legacy, null);
        Credential[] team = [everything, catalogStock, none, returnsOnly, legacyNull];

        var (foreignOwner, foreignCustomerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var foreignLicense = await AddLicenseAsync(foreignCustomerId, sectionsEnabled: true);
        var foreign = await AddOperatorAsync(foreignLicense, (int)PanelSection.All);

        // Sahip: hesabın iki lisansındaki satırlar, eski alanlar ve sorgudan sonra çevrilen anahtarlar.
        var ownerRaw = await ListOkAsync(owner, withVersion: false);
        using (var doc = JsonDocument.Parse(ownerRaw))
        {
            foreach (var row in doc.RootElement.EnumerateArray())
                row.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                [
                    "id", "licenseId", "email", "name", "role",
                    "createdAt", "lastLoginAt", "revokedAt", "permissions",
                ]);
        }
        var ownerRows = JsonSerializer.Deserialize<List<OperatorDto>>(ownerRaw, Web)!;
        ownerRows.Select(r => r.Id).Should().BeEquivalentTo(team.Select(t => t.Id));
        ownerRows.Should().OnlyContain(r => r.Role == OperatorRoles.Staff);
        Permissions(ownerRows, everything).Should().Equal(
            "payments", "orders", "catalog", "stock", "customers",
            "whatsapp", "announcements", "reports", "returns");
        Permissions(ownerRows, catalogStock).Should().Equal("catalog", "stock");
        Permissions(ownerRows, none).Should().BeEmpty();
        Permissions(ownerRows, returnsOnly).Should().Equal("returns");
        Permissions(ownerRows, legacyNull).Should().BeEmpty();
        ownerRows.Single(r => r.Id == catalogStock.Id).LicenseId.Should().Be(legacy);
        ownerRows.Single(r => r.Id == everything.Id).Email.Should().Be(everything.Email);

        // Başka müşteri: yalnız kendi satırı; satırsız müşteri boş dizi.
        var foreignRows = JsonSerializer.Deserialize<List<OperatorDto>>(
            await ListOkAsync(foreignOwner, withVersion: false), Web)!;
        foreignRows.Select(r => r.Id).Should().Equal(foreign.Id);
        var (lonelyOwner, lonelyCustomerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        await AddLicenseAsync(lonelyCustomerId, sectionsEnabled: false);
        (await ListOkAsync(lonelyOwner, withVersion: false)).Should().Be("[]");

        // Kullanılabilir bölümü olan eleman: aynı hesabın satırları, yalnız dört alan.
        foreach (var member in new[] { everything, catalogStock })
        {
            var client = Bearer(await LoginAsync(member));
            var raw = await ListOkAsync(client, withVersion: true);
            using var doc = JsonDocument.Parse(raw);
            doc.RootElement.EnumerateArray().Select(r => r.GetProperty("id").GetGuid())
                .Should().BeEquivalentTo(team.Select(t => t.Id), "eleman da hesabın bütün ekip satırlarını görür");
            foreach (var row in doc.RootElement.EnumerateArray())
                row.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                    ["id", "name", "email", "lastLoginAt"]);
            raw.Should().NotContain(enabled.ToString()).And.NotContain(legacy.ToString())
                .And.NotContain(customerId.ToString())
                .And.NotContain(foreign.Email).And.NotContain(foreign.Id.ToString());
        }

        // Yabancı müşterinin elemanı bu hesabın satırlarını görmez.
        var foreignRaw = await ListOkAsync(Bearer(await LoginAsync(foreign)), withVersion: true);
        foreach (var member in team) foreignRaw.Should().NotContain(member.Id.ToString());

        // Sıfır, yalnız returns ve eski null maske: 403, gövdede üye bilgisi yok.
        foreach (var member in new[] { none, returnsOnly, legacyNull })
        {
            var (status, body) = await ListAsync(Bearer(await LoginAsync(member)), withVersion: true);
            status.Should().Be(HttpStatusCode.Forbidden, body);
            body.Should().Contain(PanelAccessFilter.SectionForbiddenTitle);
            foreach (var other in team) body.Should().NotContain(other.Email);
        }

        // Kutucuklu lisansta sürüm reddi bölüm kararından önce gelir; liste gövdesi dönmez.
        var stale = await ListAsync(Bearer(await LoginAsync(everything)), withVersion: false);
        stale.Status.Should().Be(HttpStatusCode.Conflict, stale.Body);
        stale.Body.Should().Contain(OperatorPanelVersion.ProblemTitle).And.NotContain(catalogStock.Email);
    }

    // ---- Y06 yardımcıları ----

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Credential(Guid Id, string Email, string Password);

    private static string[] Permissions(List<OperatorDto> rows, Credential who) =>
        rows.Single(r => r.Id == who.Id).Permissions;

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<(HttpStatusCode Status, string Body)> ListAsync(HttpClient client, bool withVersion)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/panel/operators");
        if (withVersion)
            request.Headers.TryAddWithoutValidation(OperatorPanelVersion.Header, MinPanel).Should().BeTrue();
        var resp = await client.SendAsync(request);
        var body = await resp.Content.ReadAsStringAsync();
        if (resp.StatusCode == HttpStatusCode.OK)
        {
            resp.Headers.CacheControl.Should().NotBeNull("ekip yanıtı önbelleğe alınmamalı");
            resp.Headers.CacheControl!.NoStore.Should().BeTrue();
        }
        return (resp.StatusCode, body);
    }

    private async Task<string> ListOkAsync(HttpClient client, bool withVersion)
    {
        var (status, body) = await ListAsync(client, withVersion);
        status.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private async Task<string> LoginAsync(Credential who)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/operator-login")
        {
            Content = JsonContent.Create(new { email = who.Email, password = who.Password }),
        };
        request.Headers.TryAddWithoutValidation(OperatorPanelVersion.Header, MinPanel).Should().BeTrue();
        var resp = await _factory.CreateClient().SendAsync(request);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.GetProperty("token").GetString()!;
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

    private async Task<Credential> AddOperatorAsync(Guid licenseId, int? mask)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
        var credential = new Credential(Guid.NewGuid(), $"{Guid.NewGuid():N}@example.test", $"pwd-{Guid.NewGuid():N}");
        db.OperatorUsers.Add(new OperatorUser
        {
            Id = credential.Id, LicenseId = licenseId, Email = credential.Email,
            Name = Guid.NewGuid().ToString("N"), PasswordHash = hasher.Hash(credential.Password),
            Role = OperatorRoles.Staff, SectionMask = mask, CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return credential;
    }
}
