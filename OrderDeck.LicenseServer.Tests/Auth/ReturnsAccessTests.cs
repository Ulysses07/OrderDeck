using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Auth;

/// <summary>
/// Y20: <c>returns</c> anahtarı bu sürümde yalnız saklanır. İade ekranı ve uçları iade planıyla gelene kadar tek
/// başına hiçbir panel işini açmaz; eski <c>staff</c> rolü de 256 maskesinde genel iş erişimi geri getirmez. Seçim
/// gerçek sahip PUT isteğiyle kaydedilir ve gerçek SQL Server üzerinde tam döngüde okunur.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class ReturnsAccessTests(SqlServerContainerFixture sql)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record OperatorDto(Guid Id, Guid LicenseId, string Email, string Role, string[] Permissions);
    private sealed record AccessDto(bool IsOwner, Guid CustomerId, Guid? OperatorId, Guid? LicenseId, string[] Permissions);
    private sealed record Member(Guid Id, string Email, string Password);
    private sealed record LoginBody(string Token);

    [Fact]
    public async Task IadeAnahtari_Saklanir_BugunIslemAcmaz()
    {
        await using var factory = new ReturnsFactory(await sql.CreateDatabaseAsync());
        AssertSqlServer(factory);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, customerId);

        // Göçteki eski 'staff': rol staff, dokuz bölüm açık. Aynı oturum değişiklikten önce Ekip'i açar.
        var member = await SeedOperatorAsync(factory, license, (int)PanelSection.All);
        using var client = await LoginAsync(factory, member);
        (await client.GetAsync("/api/panel/operators")).StatusCode.Should().Be(HttpStatusCode.OK, "değişiklikten önce");

        // Sahip yalnız iadeyi bırakır; tekrar okumada maske 256, rol ve lisans aynı.
        var saved = await PutOkAsync(owner, member.Id, ["returns"], PanelSections.Keys(PanelSection.All));
        saved.Permissions.Should().Equal("returns");
        saved.Role.Should().Be(OperatorRoles.Staff);
        saved.LicenseId.Should().Be(license);
        (await MaskAsync(factory, member.Id)).Should().Be((int)PanelSection.Returns);
        (await ListAsync(owner)).Single(r => r.Id == member.Id).Permissions.Should().Equal("returns");

        // Elemanın kendi erişiminde yalnız bu anahtar.
        var access = await AccessAsync(client);
        access.IsOwner.Should().BeFalse();
        access.OperatorId.Should().Be(member.Id);
        access.LicenseId.Should().Be(license);
        access.Permissions.Should().Equal("returns");

        // Ekip, stok, genel müşteri ve sipariş aynı jetonla bir sonraki istekte 403.
        foreach (var path in new[]
                 {
                     "/api/panel/operators",
                     "/api/panel/stock/balances",
                     "/api/panel/customers",
                     "/api/panel/sessions?view=orders",
                 })
        {
            await ExpectProblemAsync(await client.GetAsync(path), HttpStatusCode.Forbidden,
                PanelAccessFilter.SectionForbiddenTitle, path);
        }

        // Bu sürümde hiçbir panel eylemi iade bölümüyle işaretli değil.
        var endpoints = PanelEndpoints(factory);
        endpoints.Should().NotBeEmpty();
        endpoints.Where(e => (e.Rule.AnyOf & PanelSection.Returns) != 0).Select(e => e.Name)
            .Should().BeEmpty("iade uçları iade planıyla, kendi envanter satırıyla gelir");
        (PanelAccess.UsableSections & PanelSection.Returns).Should().Be(PanelSection.None);

        // Mevcut hiçbir iş ucuna yalnız iadeyle erişilmez: her eylem yetki kapısında kalır, lisans filtresine,
        // bağlamaya ve eyleme girmez. Yalnız her elemana açık oturum uçları (erişim okuması, kendi cihazını kaldırma)
        // kapıdan geçer; istek orada durdurulur.
        factory.Probe.Reset();
        var failures = new List<string>();
        var sessionOnly = new List<string>();
        foreach (var e in endpoints)
        {
            if (e.Rule.Audience == PanelAudience.AnyOperator)
            {
                sessionOnly.Add(e.Name);
                continue;
            }
            var title = e.Rule.Audience == PanelAudience.OwnerOnly
                ? PanelAccessFilter.OwnerOnlyTitle
                : PanelAccessFilter.SectionForbiddenTitle;
            await CollectAsync(failures, await SendAsync(client, e), HttpStatusCode.Forbidden, title, e.Name);
        }
        failures.Should().BeEmpty();
        factory.Probe.Snapshot().Should().BeEmpty("reddedilen istek yetki kapısından sonrasına ulaşmaz");
        sessionOnly.Should().BeEquivalentTo("PanelAccessController.Get", "PanelDevicesController.Unregister");
        foreach (var e in endpoints.Where(e => e.Rule.Audience == PanelAudience.AnyOperator))
            await CollectAsync(failures, await SendAsync(client, e), (HttpStatusCode)PanelRouteProbeFilter.ReachedStatus,
                null, e.Name);
        failures.Should().BeEmpty();

        // Sahibin iade seçimi lisans sahibini etkilemez.
        (await owner.GetAsync("/api/panel/operators")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ---- uçlar ----

    private sealed record Endpoint(string Name, string Verb, string Route, PanelAccessAttribute Rule);

    private static List<Endpoint> PanelEndpoints(ApiFactory factory) =>
        factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(e => (Endpoint: e, Action: e.Metadata.GetMetadata<Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor>()))
            .Where(x => x.Action is not null)
            .Select(x => (x.Endpoint, Action: x.Action!, Route: x.Endpoint.RoutePattern.RawText!.Trim('/')))
            .Where(x => x.Route == "api/panel" || x.Route.StartsWith("api/panel/", StringComparison.Ordinal))
            .Select(x => new Endpoint(
                $"{x.Action.ControllerTypeInfo.Name}.{x.Action.MethodInfo.Name}",
                x.Endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Single(),
                x.Route,
                x.Endpoint.Metadata.OfType<PanelAccessAttribute>().Single()))
            .ToList();

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Endpoint e)
    {
        var path = "/" + Regex.Replace(e.Route, @"\{(\w+)(:[^}]*)?\}",
            m => m.Groups[2].Value == ":guid" ? Guid.NewGuid().ToString() : $"p{Guid.NewGuid():N}");
        using var request = new HttpRequestMessage(new HttpMethod(e.Verb), path);
        if (e.Verb is "POST" or "PUT" or "PATCH")
            request.Content = new StringContent("{", Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation(PanelRouteProbeFilter.StopHeader, "1");
        request.Headers.TryAddWithoutValidation("X-OrderDeck-Bank-License", Guid.NewGuid().ToString());
        return await client.SendAsync(request);
    }

    private static async Task CollectAsync(
        List<string> failures, HttpResponseMessage resp, HttpStatusCode status, string? title, string because)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            if (resp.StatusCode != status)
            {
                failures.Add($"{because}: {(int)resp.StatusCode} (beklenen {(int)status}) {raw}");
                return;
            }
            if (title is not null && JsonSerializer.Deserialize<ProblemDetails>(raw, Web)?.Title != title)
                failures.Add($"{because}: başlık beklenen {title} değil: {raw}");
        }
    }

    // ---- HTTP ----

    private static async Task<OperatorDto> PutOkAsync(HttpClient owner, Guid id, string[] permissions, string[] expected)
    {
        using var resp = await owner.PutAsJsonAsync($"/api/panel/operators/{id}/permissions",
            new { permissions, expectedPermissions = expected });
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        var dto = JsonSerializer.Deserialize<OperatorDto>(raw, Web)!;
        dto.Id.Should().Be(id);
        return dto;
    }

    private static async Task<List<OperatorDto>> ListAsync(HttpClient owner)
    {
        using var resp = await owner.GetAsync("/api/panel/operators");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<List<OperatorDto>>(raw, Web)!;
    }

    private static async Task<AccessDto> AccessAsync(HttpClient client)
    {
        using var resp = await client.GetAsync("/api/panel/access");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<AccessDto>(raw, Web)!;
    }

    private static async Task ExpectProblemAsync(HttpResponseMessage resp, HttpStatusCode status, string title, string because)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(status, $"{because}: {raw}");
            JsonSerializer.Deserialize<ProblemDetails>(raw, Web)!.Title.Should().Be(title, because);
        }
    }

    /// <summary>Elemanla güncel panel başlığıyla giriş yapar; başlık istemcinin bütün isteklerine eklenir.</summary>
    private static async Task<HttpClient> LoginAsync(ApiFactory factory, Member who)
    {
        var client = factory.CreateClient().WithCurrentPanel();
        var resp = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email = who.Email, password = who.Password });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        var token = (await resp.Content.ReadFromJsonAsync<LoginBody>(Web))!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    // ---- veritabanı ----

    private static void AssertSqlServer(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
    }

    /// <summary>Kutucukları henüz açılmamış etkin lisans; ilk sahip seçimi açar.</summary>
    private static async Task<Guid> AddLicenseAsync(ApiFactory factory, Guid customerId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}",
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = now.AddDays(-1), ExpiresAt = now.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    private static async Task<Member> SeedOperatorAsync(ApiFactory factory, Guid licenseId, int mask)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var password = $"pwd-{Guid.NewGuid():N}";
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
        var op = new OperatorUser
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Email = email, Name = "Ekip",
            PasswordHash = hasher.Hash(password), Role = OperatorRoles.Staff, SectionMask = mask,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.OperatorUsers.Add(op);
        await db.SaveChangesAsync();
        return new Member(op.Id, email, password);
    }

    private static async Task<int?> MaskAsync(ApiFactory factory, Guid operatorId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.OperatorUsers.AsNoTracking().Where(o => o.Id == operatorId).Select(o => o.SectionMask).SingleAsync();
    }

    /// <summary>Gerçek SQL Server; panel eşiği bağlı ve yetki kapısını geçen istek eylemden önce durdurulabilir.</summary>
    private sealed class ReturnsFactory(string connection) : RelationalApiFactory(connection)
    {
        public PanelRouteProbeLog Probe { get; } = new();

        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(Probe);
                services.AddSingleton<PanelRouteProbeFilter>();
                services.Configure<MvcOptions>(options => options.Filters.AddService<PanelRouteProbeFilter>(int.MinValue));
            });
        }
    }
}
