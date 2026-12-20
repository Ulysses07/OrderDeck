using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;

namespace OrderDeck.LicenseServer.Tests.Auth;

/// <summary>
/// Y05: her panel eylemi tek bir açık kurala bağlanır, işaretsiz veya bozuk kural elemana kapalıdır. Kutucukları
/// açılmış lisansın elemanında sürüm reddi bölüm kararından, banka lisans filtresinden, model bağlamadan ve
/// eylemden önce gelir; sürümün güncel olması tek başına hiçbir ucu açmaz. Sahip bölüm maskesinden bağımsızdır.
/// </summary>
public sealed class PanelAccessFilterTests
{
    private const string Min = "3.4.0";

    private static readonly IServiceProvider Services = BuildServices();

    [Fact]
    public async Task TumMaskeler_IsaretsizCiftVeGecersizKuralKapali()
    {
        // Kural yalnız metoda, tekil ve kalıtımsız konabilir: sınıfa yazılan izin yarın eklenen eylemi de açardı.
        var usage = typeof(PanelAccessAttribute).GetCustomAttribute<AttributeUsageAttribute>()!;
        usage.ValidOn.Should().Be(AttributeTargets.Method);
        usage.AllowMultiple.Should().BeFalse();
        usage.Inherited.Should().BeFalse();
        typeof(PanelAccessAttribute).IsSealed.Should().BeTrue();

        // G29: altı iade eylemi kuruldu; dokuz bölümün hepsi kullanılabilir, yalnız iade de.
        const PanelSection usable = PanelSection.All;
        PanelAccess.UsableSections.Should().Be(usable);
        var rules = new List<(string Name, PanelAccessAttribute Rule, Func<PanelSection, bool> Expected)>();
        for (var i = 0; i < 9; i++)
        {
            var bit = (PanelSection)(1 << i);
            rules.Add(($"tek {bit}", new PanelAccessAttribute(bit), m => (m & bit) != 0));
        }
        foreach (var pair in new[] { PanelSection.Catalog | PanelSection.Stock, PanelSection.Orders | PanelSection.Reports })
            rules.Add(($"ortak {pair}", new PanelAccessAttribute(pair), m => (m & pair) != 0));
        rules.Add(("OwnerOnly", new PanelAccessAttribute(PanelAudience.OwnerOnly), _ => false));
        rules.Add(("AnyOperator", new PanelAccessAttribute(PanelAudience.AnyOperator), _ => true));
        rules.Add(("UsableSection", new PanelAccessAttribute(PanelAudience.UsableSection), m => (m & usable) != 0));

        var failures = new List<string>();
        for (var mask = 0; mask < 512; mask++)
        {
            var sections = (PanelSection)mask;
            // Açılmış ve açılmamış lisans dönüşümlü; güncel panelde sürüm sonucu değiştirmez.
            var access = Operator(sections, enabled: mask % 2 == 0);
            access.HasUsableSection().Should().Be((sections & usable) != 0, $"maske {mask}");
            foreach (var (name, rule, expected) in rules)
            {
                var result = await RunAsync(OperatorUser(access), access, [rule]);
                if ((result is null) != expected(sections))
                    failures.Add($"maske {mask} · {name} · {(result is null ? "açık" : "kapalı")}");
                else if (result is not null)
                    await ExpectForbiddenAsync(result, rule.Audience == PanelAudience.OwnerOnly ? "owner-only" : "section-forbidden");
            }

            // İşaretsiz eylem her maskede elemana kapalı.
            if (await RunAsync(OperatorUser(access), access, []) is not { } unmarked)
                failures.Add($"maske {mask} · işaretsiz · açık");
            else
                await ExpectForbiddenAsync(unmarked, "section-forbidden");
        }
        failures.Should().BeEmpty();

        // Son kural: hiç bölüm kapalı; kullanılabilir tek bölüm, kurulan yalnız returns dahil, açık.
        var usableRule = new PanelAccessAttribute(PanelAudience.UsableSection);
        (await RunAsync(OperatorUser(Operator(PanelSection.None)), Operator(PanelSection.None), [usableRule]))
            .Should().NotBeNull("hiç bölüm yok");
        foreach (var open in new[]
                 {
                     PanelSection.Payments, PanelSection.Reports, PanelSection.Returns,
                     PanelSection.Returns | PanelSection.Stock,
                 })
            (await RunAsync(OperatorUser(Operator(open)), Operator(open), [usableRule])).Should().BeNull($"{open}");

        // Sahip: maske ve kural sonucu belirlemez; işaretsiz eylem de sahibe kapalı değildir.
        var owner = new PanelAccess(true, Guid.NewGuid(), null, null, PanelSection.All, false);
        foreach (var (name, rule, _) in rules)
            (await RunAsync(OwnerUser(owner.CustomerId), owner, [rule], version: null)).Should().BeNull(name);
        (await RunAsync(OwnerUser(owner.CustomerId), owner, [], version: null)).Should().BeNull("işaretsiz · sahip");

        // Boş, bilinmeyen, çoğul veya çelişkili metadata: 511'li elemanda bile kapalı.
        var full = Operator(PanelSection.All);
        var invalid = new (string Name, object[] Metadata)[]
        {
            ("boş", []),
            ("tanımsız hedef 0", [new PanelAccessAttribute((PanelAudience)0)]),
            ("tanımsız hedef 99", [new PanelAccessAttribute((PanelAudience)99)]),
            ("boş bölüm", [new PanelAccessAttribute(PanelSection.None)]),
            ("tanımsız bit", [new PanelAccessAttribute((PanelSection)512)]),
            ("tanımlı ve tanımsız bit", [new PanelAccessAttribute(PanelSection.Payments | (PanelSection)1024)]),
            ("çoğul aynı", [new PanelAccessAttribute(PanelSection.Payments), new PanelAccessAttribute(PanelSection.Payments)]),
            ("çelişkili hedef", [new PanelAccessAttribute(PanelAudience.OwnerOnly), new PanelAccessAttribute(PanelAudience.AnyOperator)]),
            ("çelişkili bölüm", [new PanelAccessAttribute(PanelSection.Payments), new PanelAccessAttribute(PanelAudience.UsableSection)]),
            ("ilgisiz metadata", [new AuthorizeAttribute(), new ApiControllerAttribute()]),
        };
        foreach (var (name, metadata) in invalid)
        {
            var result = await RunAsync(OperatorUser(full), full, metadata);
            result.Should().NotBeNull(name);
            await ExpectForbiddenAsync(result!, "section-forbidden");
        }

        // Eksik veya tutarsız istek verisi: doğrulamanın yazmadığı erişim sahipten de, boştan da üretilmez.
        var anyOperator = new PanelAccessAttribute(PanelAudience.AnyOperator);
        (await RunAsync(OperatorUser(full), null, [anyOperator])).Should().NotBeNull("eksik erişim");
        (await RunAsync(OperatorUser(full), owner, [anyOperator])).Should().NotBeNull("operatör jetonunda sahip erişimi");
        var forged = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(TenantClaims.PrincipalType, "customer"),
            new Claim(TenantClaims.Sub, owner.CustomerId.ToString()),
            new Claim(TenantClaims.TenantCustomerId, owner.CustomerId.ToString()),
            new Claim(TenantClaims.OperatorId, Guid.NewGuid().ToString()),
        ], "test"));
        (await RunAsync(forged, owner, [anyOperator])).Should().NotBeNull("operatör iddiası taşıyan müşteri jetonu");
    }

    [Fact]
    public async Task Surum_BolumdenVeBaglamadanOnce()
    {
        // Birim: açılmış lisansın elemanında eski panel, kural ne olursa olsun önce 409 alır.
        var enabled = Operator(PanelSection.All, enabled: true);
        object[][] anyRule =
        [
            [], [new PanelAccessAttribute(PanelAudience.AnyOperator)], [new PanelAccessAttribute(PanelSection.Payments)],
            [new PanelAccessAttribute(PanelAudience.OwnerOnly)],
        ];
        foreach (var stale in new string?[] { null, "", "3.3.9", "panel", Min + "-rc1", $"{Min},{Min}" })
        foreach (var metadata in anyRule)
            await ExpectUpdateRequiredAsync((await RunAsync(OperatorUser(enabled), enabled, metadata, version: stale))!,
                $"sürüm '{stale}'");
        // Panel dışı yolda sürüm şartı yok, kural karar verir; açılmamış lisans ve sahip başlıksız geçer.
        var any = new PanelAccessAttribute(PanelAudience.AnyOperator);
        (await RunAsync(OperatorUser(enabled), enabled, [any], path: "/api/v1/other", version: null)).Should().BeNull();
        var closedLicense = Operator(PanelSection.All, enabled: false);
        (await RunAsync(OperatorUser(closedLicense), closedLicense, [any], version: null)).Should().BeNull();

        // HTTP: aynı jeton, lisans sonradan açılır.
        await using var factory = new FilterFactory();
        var log = factory.Services.GetRequiredService<PanelAccessFilterProbeLog>();
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var licenseId = await AddLicenseAsync(factory, customerId);
        var staff = await AddOperatorAsync(factory, licenseId, (int)(PanelSection.Payments | PanelSection.Orders));
        var token = await OperatorLoginAsync(factory, staff);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Açılmamış lisansta başlıksız eleman kurala göre geçer.
        (await SendAsync(client, HttpMethod.Get, "/api/panel/filter-probe/payments", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        await OpenAsync(factory, licenseId);
        log.Reset();
        var bankRoute = $"/api/panel/bank-transfers/{Guid.NewGuid()}/revert";
        foreach (var stale in new[] { null, "3.3.9" })
        {
            var requests = new (HttpMethod Method, string Path, string? Body, bool Bank)[]
            {
                (HttpMethod.Get, "/api/panel/access", null, false),
                (HttpMethod.Get, "/api/panel/categories", null, false),
                (HttpMethod.Post, "/api/panel/categories", "{", false),
                (HttpMethod.Delete, $"/api/panel/devices/{Guid.NewGuid():N}", null, false),
                (HttpMethod.Post, bankRoute, "{", true),
                (HttpMethod.Get, "/api/panel/filter-probe/payments", null, false),
                (HttpMethod.Get, "/api/panel/filter-probe/catalog", null, false),
                (HttpMethod.Get, "/api/panel/filter-probe/any", null, false),
                (HttpMethod.Get, "/api/panel/filter-probe/unmarked", null, false),
                (HttpMethod.Post, "/api/panel/filter-probe/bank", "{", true),
            };
            foreach (var (method, path, body, bank) in requests)
            {
                var resp = await SendAsync(client, method, path, stale, body, bank ? Guid.NewGuid() : null);
                await ExpectUpdateRequiredAsync(resp, $"{method} {path} · '{stale}'");
            }
        }
        log.Snapshot().Should().Be((0, 0, 0), "sürüm reddinde banka filtresine, model bağlamaya ve eyleme girilmez");
        using (var scope = factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Categories.CountAsync())
                .Should().Be(0, "reddedilen yazma kayıt bırakmaz");

        // Güncel sürüm tek başına açmaz: izinli geçer, kapalı ve işaretsiz 403.
        (await SendAsync(client, HttpMethod.Get, "/api/panel/filter-probe/payments", Min)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(client, HttpMethod.Get, "/api/panel/filter-probe/any", Min)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(client, HttpMethod.Get, "/api/panel/filter-probe/usable", Min)).StatusCode.Should().Be(HttpStatusCode.OK);
        log.Snapshot().Should().Be((3, 0, 0));
        await ExpectForbiddenAsync(await SendAsync(client, HttpMethod.Get, "/api/panel/filter-probe/catalog", Min), "section-forbidden");
        await ExpectForbiddenAsync(await SendAsync(client, HttpMethod.Get, "/api/panel/filter-probe/unmarked", Min), "section-forbidden");
        await ExpectForbiddenAsync(await SendAsync(client, HttpMethod.Get, "/api/panel/filter-probe/owner", Min), "owner-only");
        log.Snapshot().Should().Be((3, 0, 0), "reddedilen eylem çalışmaz");

        // İzinli banka eylemi: yanlış başlık bağlamadan önce 404, başlıksız istek bağlanır ve çalışır.
        (await SendAsync(client, HttpMethod.Post, "/api/panel/filter-probe/bank", Min, "{}", Guid.NewGuid()))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        log.Snapshot().Should().Be((3, 0, 1));
        (await SendAsync(client, HttpMethod.Post, "/api/panel/filter-probe/bank", Min, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
        log.Snapshot().Should().Be((4, 1, 2));

        // Sahip başlıksız: kural ve sürüm şartı yok.
        foreach (var path in new[] { "payments", "catalog", "owner", "unmarked", "usable" })
            (await SendAsync(owner, HttpMethod.Get, $"/api/panel/filter-probe/{path}", null)).StatusCode
                .Should().Be(HttpStatusCode.OK, path);
        (await SendAsync(owner, HttpMethod.Get, "/api/panel/access", null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ---- birim yardımcıları ----

    private static IServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMvcCore();
        services.Configure<OperatorPanelOptions>(o => o.MinClientVersion = Min);
        services.AddSingleton<OperatorPanelVersion>();
        return services.BuildServiceProvider();
    }

    private static PanelAccess Operator(PanelSection sections, bool enabled = true) =>
        new(false, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), sections, enabled);

    private static ClaimsPrincipal OperatorUser(PanelAccess access) => new(new ClaimsIdentity(
    [
        new Claim(TenantClaims.PrincipalType, "operator"),
        new Claim(TenantClaims.Sub, access.OperatorId.ToString()!),
        new Claim(TenantClaims.OperatorId, access.OperatorId.ToString()!),
        new Claim(TenantClaims.TenantCustomerId, access.CustomerId.ToString()),
    ], "test"));

    private static ClaimsPrincipal OwnerUser(Guid customerId) => new(new ClaimsIdentity(
    [
        new Claim(TenantClaims.PrincipalType, "customer"),
        new Claim(TenantClaims.Sub, customerId.ToString()),
        new Claim(TenantClaims.TenantCustomerId, customerId.ToString()),
    ], "test"));

    /// <summary>Filtreyi tek eylem bağlamında çalıştırır; <see cref="PanelAccessFilter.IsAllowed"/> aynı kararı vermeli.</summary>
    private static async Task<IActionResult?> RunAsync(
        ClaimsPrincipal user, PanelAccess? access, IList<object> metadata,
        string path = "/api/panel/probe", string? version = Min)
    {
        var http = new DefaultHttpContext { RequestServices = Services, User = user };
        http.Request.Path = path;
        if (version is not null) http.Request.Headers[OperatorPanelVersion.Header] = version;
        if (access is not null) http.Features.Set(access);
        var descriptor = new ActionDescriptor { EndpointMetadata = metadata };
        var context = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), descriptor), []);

        await new PanelAccessFilter().OnAuthorizationAsync(context);
        PanelAccessFilter.IsAllowed(context).Should().Be(context.Result is null, "IsAllowed filtreyle aynı kararı vermeli");
        return context.Result;
    }

    private static Task ExpectForbiddenAsync(IActionResult result, string title)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Title.Should().Be(title);
        return Task.CompletedTask;
    }

    private static Task ExpectUpdateRequiredAsync(IActionResult result, string because)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status409Conflict, because);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Title.Should().Be(OperatorPanelVersion.ProblemTitle, because);
        return Task.CompletedTask;
    }

    // ---- HTTP yardımcıları ----

    private sealed record LoginBody(string Token);

    private sealed record Credential(string Email, string Password);

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string path, string? version, string? body = null, Guid? bankLicense = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (version is not null) request.Headers.TryAddWithoutValidation(OperatorPanelVersion.Header, version).Should().BeTrue();
        if (bankLicense is { } bank) request.Headers.TryAddWithoutValidation("X-OrderDeck-Bank-License", bank.ToString());
        return await client.SendAsync(request);
    }

    private static async Task ExpectForbiddenAsync(HttpResponseMessage resp, string title)
    {
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, raw);
        (await resp.Content.ReadFromJsonAsync<ProblemDetails>())!.Title.Should().Be(title);
    }

    private static async Task ExpectUpdateRequiredAsync(HttpResponseMessage resp, string because)
    {
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{because} · {raw}");
        var problem = (await resp.Content.ReadFromJsonAsync<ProblemDetails>())!;
        problem.Title.Should().Be(OperatorPanelVersion.ProblemTitle, because);
        problem.Detail.Should().Be(OperatorPanelVersion.ProblemDetail, because);
    }

    private static async Task<Guid> AddLicenseAsync(FilterFactory factory, Guid customerId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    private static async Task OpenAsync(FilterFactory factory, Guid licenseId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = await db.Licenses.SingleAsync(l => l.Id == licenseId);
        license.OperatorSectionsEnabledAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }

    private static async Task<Credential> AddOperatorAsync(FilterFactory factory, Guid licenseId, int mask)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
        var credential = new Credential($"{Guid.NewGuid():N}@example.test", $"pwd-{Guid.NewGuid():N}");
        db.OperatorUsers.Add(new OperatorUser
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Email = credential.Email, Name = Guid.NewGuid().ToString("N"),
            PasswordHash = hasher.Hash(credential.Password), Role = OperatorRoles.Staff, SectionMask = mask,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return credential;
    }

    private static async Task<string> OperatorLoginAsync(FilterFactory factory, Credential who)
    {
        var resp = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/operator-login",
            new { email = who.Email, password = who.Password });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<LoginBody>())!.Token;
    }

    /// <summary>
    /// Yalnız sınama denetleyicisini ekleyen fabrika; filtre Y08'den beri uygulamada genel kayıtlıdır, kayıt yoksa
    /// (ör. ileride kaldırılırsa) burada eklenir ki bu sınamalar yine gerçek sırayı ölçsün.
    /// Test derlemesi uygulama parçası yapılmaz; başka testlerin uç envanteri değişmez.
    /// </summary>
    private sealed class FilterFactory : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { ["OperatorPanel:MinClientVersion"] = Min };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<PanelAccessFilterProbeLog>();
                services.AddControllers().ConfigureApplicationPartManager(
                    manager => manager.FeatureProviders.Add(new ProbeControllers()));
                services.Configure<MvcOptions>(options =>
                {
                    if (!options.Filters.Any(IsPanelAccessFilter)) options.Filters.Add<PanelAccessFilter>();
                });
            });
        }

        private static bool IsPanelAccessFilter(IFilterMetadata filter) =>
            filter is PanelAccessFilter
            || (filter is TypeFilterAttribute type && type.ImplementationType == typeof(PanelAccessFilter))
            || (filter is ServiceFilterAttribute service && service.ServiceType == typeof(PanelAccessFilter));

        private sealed class ProbeControllers : IApplicationFeatureProvider<ControllerFeature>
        {
            public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
            {
                var probe = typeof(PanelAccessFilterProbeController).GetTypeInfo();
                if (!feature.Controllers.Contains(probe)) feature.Controllers.Add(probe);
            }
        }
    }
}

/// <summary>Sınama denetleyicisinin eylem, model bağlama ve kaynak filtresi sayaçları.</summary>
public sealed class PanelAccessFilterProbeLog
{
    private int _actions;
    private int _binds;
    private int _resources;

    public void Action() => Interlocked.Increment(ref _actions);
    public void Bind() => Interlocked.Increment(ref _binds);
    public void Resource() => Interlocked.Increment(ref _resources);

    public (int Actions, int Binds, int Resources) Snapshot() =>
        (Volatile.Read(ref _actions), Volatile.Read(ref _binds), Volatile.Read(ref _resources));

    public void Reset()
    {
        Interlocked.Exchange(ref _actions, 0);
        Interlocked.Exchange(ref _binds, 0);
        Interlocked.Exchange(ref _resources, 0);
    }
}

/// <summary>Yalnız <c>PanelAccessFilterTests</c> fabrikasının eklediği, kuralları gerçek metadata ile taşıyan uçlar.</summary>
[ApiController]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
[Route("api/panel/filter-probe")]
public sealed class PanelAccessFilterProbeController(PanelAccessFilterProbeLog log) : ControllerBase
{
    [HttpGet("payments")]
    [PanelAccess(PanelSection.Payments)]
    public IActionResult Payments() => Hit();

    [HttpGet("catalog")]
    [PanelAccess(PanelSection.Catalog)]
    public IActionResult Catalog() => Hit();

    [HttpGet("owner")]
    [PanelAccess(PanelAudience.OwnerOnly)]
    public IActionResult Owner() => Hit();

    [HttpGet("any")]
    [PanelAccess(PanelAudience.AnyOperator)]
    public IActionResult Any() => Hit();

    [HttpGet("usable")]
    [PanelAccess(PanelAudience.UsableSection)]
    public IActionResult Usable() => Hit();

    [HttpGet("unmarked")]
    public IActionResult Unmarked() => Hit();

    [HttpPost("bank")]
    [PanelAccess(PanelSection.Payments)]
    [TypeFilter(typeof(PanelAccessFilterProbeResourceFilter), Order = -1)]
    [TypeFilter(typeof(PanelBankLicenseScopeFilter))]
    public IActionResult Bank([ModelBinder(typeof(PanelAccessFilterProbeBinder))] string probe) => Hit();

    private IActionResult Hit()
    {
        log.Action();
        return Ok();
    }
}

/// <summary>Banka filtresinden önce çalışan kaynak filtresi; girildiyse sayar.</summary>
public sealed class PanelAccessFilterProbeResourceFilter(PanelAccessFilterProbeLog log) : IAsyncResourceFilter
{
    public Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        log.Resource();
        return next();
    }
}

/// <summary>Model bağlamaya girildiyse sayar.</summary>
public sealed class PanelAccessFilterProbeBinder(PanelAccessFilterProbeLog log) : IModelBinder
{
    public Task BindModelAsync(ModelBindingContext bindingContext)
    {
        log.Bind();
        bindingContext.Result = ModelBindingResult.Success("bound");
        return Task.CompletedTask;
    }
}
