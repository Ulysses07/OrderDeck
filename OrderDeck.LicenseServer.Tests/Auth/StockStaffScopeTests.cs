using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.Controllers.Licenses;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Auth;

/// <summary>
/// Stok elemanı rolü (Faz 1a). Y08'den beri kapsam rolden değil bölümlerden gelir: göçteki stok elemanı
/// <c>catalog</c> + <c>stock</c> taşır ve yalnız bu bölümlerin kurallı uçlarına girer; geri kalanı 403
/// <c>section-forbidden</c>.
/// </summary>
public partial class StockStaffScopeTests : IClassFixture<OperatorPanelApiFactory>
{
    private readonly ApiFactory _factory;
    public StockStaffScopeTests(OperatorPanelApiFactory f) => _factory = f;

    private sealed record OperatorDto(
        Guid Id, Guid LicenseId, string Email, string Name, string Role,
        DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, DateTimeOffset? RevokedAt, string[] Permissions);

    private sealed record OperatorLoginResp(
        string Token, DateTimeOffset ExpiresAt, Guid OperatorId, Guid TenantCustomerId,
        string Email, string Name, string Role, string RefreshToken, DateTimeOffset RefreshExpiresAt);

    private sealed record Balance(Guid ProductId, int Quantity);
    private sealed record ProductPage(List<ProductCostView> Items);

    /// <summary>
    /// Ürün yanıtının yalnız bu testleri ilgilendiren dilimi; gerisi okunmuyor.
    /// <c>Name</c> bilerek burada: maskenin ucu KAPATMADIĞINI, sadece tek alanı
    /// boşalttığını aynı yanıtta göstermek için.
    /// </summary>
    private sealed record ProductCostView(Guid Id, string Name, decimal? Cost);

    private static Task<HttpResponseMessage> CreateProductAsync(
        HttpClient client, string name, decimal? cost)
        => client.PostAsJsonAsync("/api/panel/products",
            new { name, defaultPrice = 250m, cost });

    /// <summary>Maliyeti taşıyan ürün kartı: katalog görünümü (Y11).</summary>
    private static async Task<ProductCostView> ReadProductAsync(HttpClient client, Guid id)
    {
        var resp = await client.GetAsync($"/api/panel/products/{id}?view=catalog");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await resp.Content.ReadFromJsonAsync<ProductCostView>())!;
    }

    private static async Task<string?> TitleAsync(HttpResponseMessage resp)
    {
        var json = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
    }

    private async Task<HttpClient> SeedOwnerAsync() => (await SeedOwnerWithIdAsync()).Client;

    private async Task<(HttpClient Client, Guid CustomerId)> SeedOwnerWithIdAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        await AddLicenseAsync(customerId, DateTimeOffset.UtcNow);
        return (client, customerId);
    }

    private async Task AddLicenseAsync(Guid customerId, DateTimeOffset issuedAt)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Licenses.Add(new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId,
            LicenseKey = "LDK-STOK-" + Guid.NewGuid().ToString("N"),
            SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = issuedAt,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        });
        await db.SaveChangesAsync();
    }

    private static Task<HttpResponseMessage> InviteAsync(
        HttpClient ownerClient, string? role)
        => ownerClient.PostAsJsonAsync("/api/panel/operators", new
        {
            email = $"op-{Guid.NewGuid():N}@example.com",
            name = "Depo",
            password = "pwd-" + Guid.NewGuid().ToString("N"),
            role,
        });

    private async Task<HttpClient> OperatorClientAsync(HttpClient ownerClient, string role)
        => WithAccess((await LoginOperatorAsync(ownerClient, role)).Token);

    /// <summary>Elemanın jetonunu ve güncel panel başlığını taşıyan istemci.</summary>
    private HttpClient WithAccess(string token)
    {
        var client = _factory.CreateClient().WithCurrentPanel();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>
    /// Göçteki elemanı canlandırır: rolünün eski bölümleri (staff → dokuz, stock → katalog ve stok) davette açıkça
    /// seçilir. Açık seçim lisansın kutucuklarını açar; giriş ve yenileme güncel panel başlığıyla yapılır.
    /// </summary>
    private Task<OperatorLoginResp> LoginOperatorAsync(HttpClient ownerClient, string role)
        => LoginOperatorAsync(ownerClient, role, OperatorPanelTestKit.MigratedPermissions(role));

    /// <summary>Rolden bağımsız, davette açıkça verilen bölüm seçimiyle giriş yapan eleman.</summary>
    private async Task<OperatorLoginResp> LoginOperatorAsync(HttpClient ownerClient, string role, string[] permissions)
    {
        var email = $"op-{Guid.NewGuid():N}@example.com";
        var password = "pwd-" + Guid.NewGuid().ToString("N");

        var invite = await ownerClient.PostAsJsonAsync("/api/panel/operators",
            new { email, name = "Depo", password, role, permissions });
        invite.StatusCode.Should().Be(HttpStatusCode.Created);

        using var anon = _factory.CreateClient().WithCurrentPanel();
        var login = await anon.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await login.Content.ReadFromJsonAsync<OperatorLoginResp>())!;
        body.Role.Should().Be(role);

        return body;
    }

    private async Task<OperatorLoginResp> RefreshAsync(OperatorLoginResp login)
    {
        using var anon = _factory.CreateClient().WithCurrentPanel();
        var response = await anon.PostAsJsonAsync("/api/v1/auth/operator-refresh", new { login.RefreshToken });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var next = (await response.Content.ReadFromJsonAsync<OperatorLoginResp>())!;
        next.RefreshToken.Should().NotBeNullOrEmpty().And.NotBe(login.RefreshToken);
        next.OperatorId.Should().Be(login.OperatorId);
        next.TenantCustomerId.Should().Be(login.TenantCustomerId);
        next.Email.Should().Be(login.Email);
        next.Name.Should().Be(login.Name);
        return next;
    }

    private async Task AssertRejectedAsync(OperatorLoginResp login)
    {
        using var client = WithAccess(login.Token);
        (await client.GetAsync("/api/panel/stock/balances")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var anon = _factory.CreateClient().WithCurrentPanel();
        (await anon.PostAsJsonAsync("/api/v1/auth/operator-refresh", new { login.RefreshToken }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // İmza geçerli kalsın, yalnız sınanan alanlar değişsin.
    private HttpClient WithModifiedClaims(string token, Action<JwtPayload> change)
    {
        var key = _factory.Services.GetRequiredService<IOptions<JwtOptions>>().Value.SecretKey;
        var signing = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256);
        var handler = new JwtSecurityTokenHandler();
        var payload = handler.ReadJwtToken(token).Payload;
        change(payload);
        return WithAccess(handler.WriteToken(new JwtSecurityToken(new JwtHeader(signing), payload)));
    }

    private HttpClient ExpiredAccess(string token)
        => WithModifiedClaims(token, payload =>
        {
            payload[JwtRegisteredClaimNames.Nbf] = DateTimeOffset.UtcNow.AddMinutes(-16).ToUnixTimeSeconds();
            payload[JwtRegisteredClaimNames.Exp] = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds();
        });

    [Fact]
    public async Task StockStaff_OnBesDakikaSonraAyniYetkiyleYenilenir()
    {
        var (owner, customerId) = await SeedOwnerWithIdAsync();
        var created = await CreateProductAsync(owner, "Depo ürünü", cost: 100m);
        var product = (await created.Content.ReadFromJsonAsync<ProductCostView>())!;
        var orderId = await AddSaleAsync(customerId, product.Id);
        (await ReadMovementAsync(owner, product.Id)).OrderId.Should().Be(orderId);
        (await ReadProductAsync(owner, product.Id)).Cost.Should().Be(100m);

        var loginStarted = DateTimeOffset.UtcNow;
        var login = await LoginOperatorAsync(owner, OperatorRoles.Stock);
        login.RefreshToken.Should().NotBeNullOrEmpty();
        AssertLifetimes(login, loginStarted);
        using var expired = ExpiredAccess(login.Token);
        (await expired.GetAsync("/api/panel/products?view=stock")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var refreshStarted = DateTimeOffset.UtcNow;
        var next = await RefreshAsync(login);
        AssertLifetimes(next, refreshStarted);
        next.Role.Should().Be(OperatorRoles.Stock);
        using var stock = WithAccess(next.Token);
        (await stock.GetAsync("/api/panel/products?view=stock")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await stock.GetAsync("/api/panel/customers")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await stock.GetAsync($"/api/panel/sessions/{Guid.NewGuid()}/orders"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ReadProductAsync(stock, product.Id)).Cost.Should().BeNull();
        (await ReadMovementAsync(stock, product.Id)).OrderId.Should().BeNull();

        using var expiredNext = ExpiredAccess(next.Token);
        (await expiredNext.GetAsync("/api/panel/products?view=stock")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var anon = _factory.CreateClient().WithCurrentPanel();
        (await anon.PostAsJsonAsync("/api/v1/auth/operator-logout", new { next.RefreshToken }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await anon.PostAsJsonAsync("/api/v1/auth/operator-refresh", new { next.RefreshToken }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static void AssertLifetimes(OperatorLoginResp login, DateTimeOffset started)
    {
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(login.Token);
        login.ExpiresAt.Should().BeCloseTo(jwt.ValidFrom.AddMinutes(15), TimeSpan.FromSeconds(1));
        login.ExpiresAt.Should().BeCloseTo(jwt.ValidTo, TimeSpan.FromSeconds(1));
        login.RefreshExpiresAt.Should().BeOnOrAfter(started.AddDays(30))
            .And.BeOnOrBefore(DateTimeOffset.UtcNow.AddDays(30));
    }

    private static async Task<Guid> CreateWithStockAsync(HttpClient owner, string name, int quantity)
    {
        var created = await CreateProductAsync(owner, name, cost: null);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var productId = (await created.Content.ReadFromJsonAsync<ProductCostView>())!.Id;
        (await owner.PostAsJsonAsync("/api/panel/stock/entries", new { productId, quantity }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        return productId;
    }

    private async Task<(HttpClient Owner, OperatorLoginResp Login, Guid ProductA, Guid ProductB)>
        SeedTwoLicensesAsync(string role)
    {
        // Önce B'yi kur ki davet B'ye bağlansın. Daha eski A eklenince sahip A'yı seçer.
        var (owner, customerId) = await SeedOwnerWithIdAsync();
        var productB = await CreateWithStockAsync(owner, "Ürün B", 3);
        var login = await LoginOperatorAsync(owner, role);
        await AddLicenseAsync(customerId, DateTimeOffset.UtcNow.AddDays(-1));
        var productA = await CreateWithStockAsync(owner, "Ürün A", 7);
        return (owner, login, productA, productB);
    }

    private static async Task AssertOnlyProductAsync(HttpClient client, Guid productId, int quantity)
    {
        var balances = await client.GetFromJsonAsync<List<Balance>>("/api/panel/stock/balances");
        var row = balances.Should().ContainSingle().Which;
        row.Quantity.Should().Be(quantity);
        row.ProductId.Should().Be(productId);
        var page = await client.GetFromJsonAsync<ProductPage>("/api/panel/products?view=stock");
        page!.Items.Should().ContainSingle().Which.Id.Should().Be(productId);
    }

    [Fact]
    public async Task StokRolu_SayimGoruntusu_YalnizSayimAlanlariniDondurur()
    {
        var kit = await SalesCommandTestKit.CreateAsync(_factory, SalesSyncMode.Off);
        var (productId, variantId) = await kit.SeedVariantAsync();
        var shipment = await kit.SeedShipmentAsync(Guid.NewGuid().ToString("N"), ShipmentStatus.Held, 100m, false);
        var order = await kit.SeedOrderAsync(null, o =>
        {
            o.ProductId = productId;
            o.ProductVariantId = variantId;
            o.ShipmentId = shipment.Id;
            o.CustomerId = shipment.CustomerId;
        });
        await kit.SeedSaleMovementAsync(order);
        using var stock = await OperatorClientAsync(kit.Client, OperatorRoles.Stock);
        var response = await stock.GetAsync($"/api/panel/stock/count-context?productId={productId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var image = await response.Content.ReadFromJsonAsync<JsonElement>();
        image.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            "productId", "version", "axes", "unshippedCount", "unknownShipmentCount", "rows");
        image.GetProperty("unshippedCount").GetInt32().Should().Be(1);
        image.GetProperty("unknownShipmentCount").GetInt32().Should().Be(0);
        var axis = image.GetProperty("axes").EnumerateArray().Single();
        axis.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("name", "role");
        var rows = image.GetProperty("rows").EnumerateArray().ToArray();
        rows.Should().HaveCount(2);
        foreach (var row in rows)
            row.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
                "productVariantId", "axisValues", "isActive", "quantity", "unshippedCount", "unknownShipmentCount");
        rows[1].GetProperty("axisValues").EnumerateArray().Single().GetString().Should().Be("M");
        rows[1].GetProperty("quantity").GetInt32().Should().Be(-1);
        rows[1].GetProperty("unshippedCount").GetInt32().Should().Be(1);
    }

    [Theory]
    [InlineData(OperatorRoles.Stock)]
    [InlineData(OperatorRoles.Staff)]
    public async Task IkiLisans_OperatorYalnizB_SilininceErisemez(string role)
    {
        var (owner, login, a, b) = await SeedTwoLicensesAsync(role);
        using var before = WithAccess(login.Token);
        await AssertOnlyProductAsync(before, b, 3);
        await AssertOnlyProductAsync(owner, a, 7);
        (await before.GetAsync($"/api/panel/stock/count-context?productId={a}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await before.GetAsync($"/api/panel/stock/count-context?productId={b}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var next = await RefreshAsync(login);
        using var after = WithAccess(next.Token);
        await AssertOnlyProductAsync(after, b, 3);
        var edit = new { name = "Yeni başlık", defaultPrice = 250m };
        (await after.PostAsJsonAsync("/api/panel/stock/entries", new { productId = a, quantity = 2 }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await after.PutAsJsonAsync($"/api/panel/products/{a}", edit))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await after.PostAsJsonAsync("/api/panel/stock/entries", new { productId = b, quantity = 2 }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await after.PutAsJsonAsync($"/api/panel/products/{b}", edit))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await AssertOnlyProductAsync(owner, a, 7);
        await AssertOnlyProductAsync(after, b, 5);
        (await ReadProductAsync(owner, a)).Name.Should().Be("Ürün A");
        (await ReadProductAsync(after, b)).Name.Should().Be(edit.name);

        (await owner.DeleteAsync($"/api/panel/operators/{login.OperatorId}"))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        await AssertRejectedAsync(next);
    }

    [Fact]
    public async Task IkiLisans_KategoriVaryantFotografYayinKoduVeBarkodBYeBagli()
    {
        var (owner, login, a, b) = await SeedTwoLicensesAsync(OperatorRoles.Stock);
        using var stock = WithAccess(login.Token);
        (await stock.PostAsJsonAsync("/api/panel/categories", new { name = "Raf" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await owner.GetFromJsonAsync<List<object>>("/api/panel/categories")).Should().BeEmpty();
        (await stock.GetFromJsonAsync<List<object>>("/api/panel/categories")).Should().ContainSingle();
        (await stock.PostAsJsonAsync($"/api/panel/products/{a}/variants", new { isActive = true }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        foreach (var route in new[] { "photos", "broadcast-codes?view=stock" })
        {
            (await stock.GetAsync($"/api/panel/products/{a}/{route}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await stock.GetAsync($"/api/panel/products/{b}/{route}")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var licenseB = await db.Products.Where(p => p.Id == b).Select(p => p.LicenseId).SingleAsync();
        var counter = db.BarcodeCounters.Where(c => c.LicenseId == licenseB).Select(c => (long?)c.Next);
        var before = await counter.SingleOrDefaultAsync() ?? 1;
        (await stock.PostAsync("/api/panel/barcodes/next?count=1", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await counter.SingleAsync()).Should().Be(before + 1);
    }

    public enum Engel { OperatorIptal, LisansIptal, LisansSuresiDoldu, LisansSahibiDegisti }

    [Theory]
    [InlineData(Engel.OperatorIptal)]
    [InlineData(Engel.LisansIptal)]
    [InlineData(Engel.LisansSuresiDoldu)]
    [InlineData(Engel.LisansSahibiDegisti)]
    public async Task GuncelBagGecersizse_ErisimVeYenilemeReddedilir(Engel engel)
    {
        var owner = await SeedOwnerAsync();
        var login = await LoginOperatorAsync(owner, OperatorRoles.Stock);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var op = await db.OperatorUsers.Include(o => o.License).SingleAsync(o => o.Id == login.OperatorId);
        var now = DateTimeOffset.UtcNow;
        switch (engel)
        {
            case Engel.OperatorIptal: op.RevokedAt = now; break;
            case Engel.LisansIptal: op.License.RevokedAt = now; break;
            case Engel.LisansSuresiDoldu: op.License.ExpiresAt = now.AddMinutes(-1); break;
            case Engel.LisansSahibiDegisti: op.License.CustomerId = (await SeedOwnerWithIdAsync()).CustomerId; break;
        }
        await db.SaveChangesAsync();
        await AssertRejectedAsync(login);
    }

    [Fact]
    public async Task StaffStokOlunca_EskiVeRolsuzErisimKesilir_YenilemedeStokYetkisiVerilir()
    {
        var owner = await SeedOwnerAsync();
        var login = await LoginOperatorAsync(owner, OperatorRoles.Staff);
        using var staff = WithAccess(login.Token);
        using var legacy = WithModifiedClaims(login.Token, p => p.Remove(TenantClaims.OperatorRole));
        (await legacy.GetAsync("/api/panel/customers")).StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var client in new[] { staff, legacy })
            (await AccessKeysAsync(client)).Should().Equal(PanelSections.Keys(PanelSection.All));

        // Rol ve maske ayrı ayrı değişir. Önce yalnız maske: S05 rolü doğrular, bölümleri jetondan değil her istekte
        // veritabanından okur; aynı jeton (rolsüz eski jeton dahil) geçerli kalır ve yeni seçimi görür.
        const int catalogStock = (int)(PanelSection.Catalog | PanelSection.Stock);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var op = await db.OperatorUsers.SingleAsync(o => o.Id == login.OperatorId);
            op.SectionMask = catalogStock;
            await db.SaveChangesAsync();
        }
        foreach (var client in new[] { staff, legacy })
            (await AccessKeysAsync(client)).Should().Equal("catalog", "stock");

        // Sonra yalnız rol (maske aynı kalır): eski ve rolsüz erişim kesilir.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var op = await db.OperatorUsers.SingleAsync(o => o.Id == login.OperatorId);
            op.Role = OperatorRoles.Stock;
            await db.SaveChangesAsync();
            op.SectionMask.Should().Be(catalogStock);
        }
        (await staff.GetAsync("/api/panel/customers")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await legacy.GetAsync("/api/panel/customers")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await staff.GetAsync("/api/panel/access")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var next = await RefreshAsync(login);
        next.Role.Should().Be(OperatorRoles.Stock);
        using var stock = WithAccess(next.Token);
        (await stock.GetAsync("/api/panel/products?view=stock")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await stock.GetAsync("/api/panel/customers")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AccessKeysAsync(stock)).Should().Equal("catalog", "stock");
    }

    /// <summary>Oturumun kendi bölüm anahtarları (<c>GET /api/panel/access</c>).</summary>
    private static async Task<string[]> AccessKeysAsync(HttpClient client)
    {
        var resp = await client.GetAsync("/api/panel/access");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.GetProperty("permissions").EnumerateArray().Select(e => e.GetString()!).ToArray();
    }

    [Fact]
    public async Task OperatorKimligi_EksikVeyaTutarsizsaSahipYolunaDusmez()
    {
        var owner = await SeedOwnerAsync();
        var login = await LoginOperatorAsync(owner, OperatorRoles.Stock);
        foreach (var claim in new[] { TenantClaims.Sub, TenantClaims.OperatorId, TenantClaims.TenantCustomerId,
                     TenantClaims.PrincipalType, TenantClaims.OperatorRole })
        {
            using var missing = WithModifiedClaims(login.Token, p => p.Remove(claim));
            (await missing.GetAsync("/api/panel/products?view=stock"))
                .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "{0} alanı eksik", claim);
            using var wrong = WithModifiedClaims(login.Token, p => p[claim] = Guid.NewGuid().ToString());
            (await wrong.GetAsync("/api/panel/products?view=stock"))
                .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "{0} alanı geçersiz", claim);
        }
    }

    /// <summary>
    /// Y04: imzası geçerli ama tutarsız müşteri jetonunda (sub ≠ tcid, ya da kimlik türü yok) doğrulama erişim
    /// yazmaz. Erişim okuması sahip ya da boş liste uydurmaz: 403 <c>panel-access-unavailable</c>, Türkçe açıklama,
    /// gövdede izin yok.
    /// </summary>
    [Fact]
    public async Task TutarsizMusteriJetonu_ErisimOkumasi403_IzinYok()
    {
        var (_, customerId, jwt) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        await AddLicenseAsync(customerId, DateTimeOffset.UtcNow);

        using (var consistent = WithAccess(jwt))
            (await AccessKeysAsync(consistent)).Should().Equal(PanelSections.Keys(PanelSection.All));

        foreach (var (why, change) in new (string, Action<JwtPayload>)[]
                 {
                     ("sub ≠ tcid", p => p[TenantClaims.TenantCustomerId] = Guid.NewGuid().ToString()),
                     ("kimlik türü yok", p => p.Remove(TenantClaims.PrincipalType)),
                 })
        {
            using var client = WithModifiedClaims(jwt, change);
            var resp = await client.GetAsync("/api/panel/access");
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{why}: {raw}");
            using var doc = JsonDocument.Parse(raw);
            doc.RootElement.GetProperty("title").GetString().Should().Be(PanelAccessController.UnavailableTitle, why);
            doc.RootElement.GetProperty("detail").GetString().Should().Be("Erişim bilgisi okunamadı, yeniden giriş yapın.", why);
            doc.RootElement.TryGetProperty("permissions", out _).Should().BeFalse($"{why}: izin listesi uydurulmaz");
            doc.RootElement.TryGetProperty("isOwner", out _).Should().BeFalse(why);
        }
    }

    /// <summary>
    /// Faz 1a ÖNCESİ üretilmiş bir operatör token'ını birebir taklit eder: claim
    /// listesi <c>JwtTokenService.IssueOperatorToken</c> ile aynı, yalnız
    /// <c>oprole</c> YOK. Token üretim imzalayıcısının anahtarı/issuer'ı/
    /// audience'ı ile kuruluyor; başka yolu yok — servis bugün rolü her zaman
    /// ekliyor, yani bu şekli yalnız elle kurabiliriz.
    /// </summary>
    private async Task<HttpClient> LegacyOperatorClientWithoutRoleClaimAsync(
        HttpClient ownerClient, Guid tenantCustomerId)
    {
        var email = $"op-{Guid.NewGuid():N}@example.com";
        var invite = await ownerClient.PostAsJsonAsync("/api/panel/operators", new
        {
            email, name = "Eski operatör",
            password = "pwd-" + Guid.NewGuid().ToString("N"),
            role = OperatorRoles.Staff,
            // Göçteki eski staff gibi dokuz bölüm açık (Y07).
            permissions = OperatorPanelTestKit.MigratedPermissions(OperatorRoles.Staff),
        });
        invite.StatusCode.Should().Be(HttpStatusCode.Created);
        var operatorId = (await invite.Content.ReadFromJsonAsync<OperatorDto>())!.Id;

        using var scope = _factory.Services.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<JwtOptions>>().Value;
        var signing = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.SecretKey)),
            SecurityAlgorithms.HmacSha256);

        var jwt = new JwtSecurityToken(
            issuer: options.Issuer,
            audience: JwtOptions.CustomerAudience,
            claims:
            [
                new Claim(TenantClaims.Sub, operatorId.ToString()),
                new Claim(TenantClaims.TenantCustomerId, tenantCustomerId.ToString()),
                new Claim(TenantClaims.PrincipalType, "operator"),
                new Claim(TenantClaims.OperatorId, operatorId.ToString()),
                new Claim("email", email),
            ],
            notBefore: DateTime.UtcNow,
            expires: DateTime.UtcNow.AddMinutes(15),
            signingCredentials: signing);
        var token = new JwtSecurityTokenHandler().WriteToken(jwt);

        // Güvenlik ağı: claim adı yarın değişirse test sessizce anlamsızlaşmasın.
        new JwtSecurityTokenHandler().ReadJwtToken(token).Claims
            .Should().NotContain(c => c.Type == TenantClaims.OperatorRole,
                "testin bütün anlamı rolsüz token");

        return WithAccess(token);
    }

    /// <summary>Seçimsiz davet (Y07): rol yoksa staff yazılır, ama rol bölüm açmaz ve lisans açılmaz.</summary>
    [Fact]
    public async Task Invite_without_a_role_still_creates_a_staff_operator()
    {
        var owner = await SeedOwnerAsync();

        var resp = await InviteAsync(owner, role: null);

        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var dto = (await resp.Content.ReadFromJsonAsync<OperatorDto>())!;
        dto.Role.Should().Be("staff");
        await AssertNoSectionsAsync(dto);
    }

    /// <summary>Seçimsiz stok daveti (Y07): rol korunur, göçteki katalog + stok eşlemesi yeni davete uygulanmaz.</summary>
    [Fact]
    public async Task Invite_creates_a_stock_operator()
    {
        var owner = await SeedOwnerAsync();

        var resp = await InviteAsync(owner, role: "stock");

        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var dto = (await resp.Content.ReadFromJsonAsync<OperatorDto>())!;
        dto.Role.Should().Be("stock");
        await AssertNoSectionsAsync(dto);
    }

    private async Task AssertNoSectionsAsync(OperatorDto dto)
    {
        dto.Permissions.Should().BeEmpty();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var row = await db.OperatorUsers.AsNoTracking().Where(o => o.Id == dto.Id)
            .Select(o => new { o.SectionMask, o.License.OperatorSectionsEnabledAt }).SingleAsync();
        row.SectionMask.Should().Be(0);
        row.OperatorSectionsEnabledAt.Should().BeNull();
    }

    [Fact]
    public async Task Invite_400_on_an_unknown_role()
    {
        var owner = await SeedOwnerAsync();

        var resp = await InviteAsync(owner, role: "admin");

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(resp)).Should().Be("invalid-role");
    }

    [Fact]
    public async Task Invite_400_when_someone_tries_to_mint_an_owner()
    {
        var owner = await SeedOwnerAsync();

        var resp = await InviteAsync(owner, role: "owner");

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(resp)).Should().Be("invalid-role");
    }

    [Fact]
    public async Task Stock_operator_can_reach_the_catalog()
    {
        var owner = await SeedOwnerAsync();
        var stock = await OperatorClientAsync(owner, "stock");

        var products = await stock.GetAsync("/api/panel/products?view=catalog");
        var categories = await stock.GetAsync("/api/panel/categories");

        products.StatusCode.Should().Be(HttpStatusCode.OK);
        categories.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Stock_operator_is_blocked_from_the_customer_list()
    {
        var owner = await SeedOwnerAsync();
        var stock = await OperatorClientAsync(owner, "stock");

        var resp = await stock.GetAsync("/api/panel/customers");

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await TitleAsync(resp)).Should().Be("section-forbidden");
    }

    [Fact]
    public async Task Stock_operator_is_blocked_from_orders()
    {
        var owner = await SeedOwnerAsync();
        var stock = await OperatorClientAsync(owner, "stock");

        // Sipariş listesi PanelOrdersController'da oturum altında duruyor
        // ("/api/panel/orders" diye bir uç yok). Kapı action'dan önce çalıştığı
        // için oturumun gerçekten var olması gerekmiyor.
        var resp = await stock.GetAsync($"/api/panel/sessions/{Guid.NewGuid()}/orders");

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        // 403 birçok sebepten dönebilir; testin DOĞRU sebebi doğrulaması lazım.
        (await TitleAsync(resp)).Should().Be("section-forbidden");
    }

    /// <summary>
    /// Geriye dönük uyumluluk: <c>oprole</c> claim'i Faz 1a ile geldi, yani
    /// sahadaki her ESKİ operatör token'ı onu taşımıyor. Doğru davranış, rol
    /// yokken eski <c>staff</c> davranışını sürdürmek — kapı yalnız "stock"
    /// değerine tepki verir. Kapı yarın "rol yoksa kapat" diye çevrilirse
    /// sahadaki bütün eski token'lar sessizce kilitlenir; bu test o değişikliği
    /// süit yeşilken geçmeye bırakmaz.
    /// </summary>
    [Fact]
    public async Task Operator_token_without_the_role_claim_keeps_full_access()
    {
        var (owner, customerId) = await SeedOwnerWithIdAsync();
        var legacy = await LegacyOperatorClientWithoutRoleClaimAsync(owner, customerId);

        // Stok kısıtına takılan uç (işaretsiz) ve açık uç — ikisi de 200 olmalı.
        var customers = await legacy.GetAsync("/api/panel/customers");
        var products = await legacy.GetAsync("/api/panel/products?view=catalog");

        customers.StatusCode.Should().Be(HttpStatusCode.OK);
        products.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Staff_operator_still_reaches_the_customer_list()
    {
        var owner = await SeedOwnerAsync();
        var staff = await OperatorClientAsync(owner, "staff");

        var resp = await staff.GetAsync("/api/panel/customers");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Owner_token_is_unaffected_by_the_gate()
    {
        var owner = await SeedOwnerAsync();

        var resp = await owner.GetAsync("/api/panel/customers");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Stock_operator_reads_the_product_but_not_its_cost()
    {
        var owner = await SeedOwnerAsync();
        var stock = await OperatorClientAsync(owner, "stock");

        var created = await CreateProductAsync(owner, "Maliyetli ürün", cost: 100m);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<ProductCostView>())!.Id;

        var stockView = await ReadProductAsync(stock, id);
        var ownerView = await ReadProductAsync(owner, id);

        // Uç açık — kart okunuyor; yalnız maliyet alanı boş dönüyor.
        stockView.Name.Should().Be("Maliyetli ürün");
        stockView.Cost.Should().BeNull();
        ownerView.Cost.Should().Be(100m);
    }

    [Fact]
    public async Task Staff_operator_still_reads_the_cost()
    {
        var owner = await SeedOwnerAsync();
        var staff = await OperatorClientAsync(owner, "staff");

        var created = await CreateProductAsync(owner, "Staff görür", cost: 100m);
        var id = (await created.Content.ReadFromJsonAsync<ProductCostView>())!.Id;

        var staffView = await ReadProductAsync(staff, id);

        staffView.Cost.Should().Be(100m);
    }

    /// <summary>
    /// Hareket dökümü stok elemanına açık, ama <c>orderId</c> siparişe götüren
    /// bir tutamaç — spec'in "sipariş bilgisini göremez" kuralı tam olarak bunu
    /// kapsıyor. Maliyet maskesiyle aynı biçim: uç kapanmıyor, tek alan boşalıyor.
    /// </summary>
    [Fact]
    public async Task Stock_operator_reads_the_movement_but_not_its_order_id()
    {
        var (owner, customerId) = await SeedOwnerWithIdAsync();
        var stock = await OperatorClientAsync(owner, "stock");

        var created = await CreateProductAsync(owner, "Satılan ürün", cost: null);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var productId = (await created.Content.ReadFromJsonAsync<ProductCostView>())!.Id;
        var orderId = await AddSaleAsync(customerId, productId);

        var stockView = await ReadMovementAsync(stock, productId);
        var ownerView = await ReadMovementAsync(owner, productId);

        // Uç açık — hareket okunuyor; yalnız sipariş bağı boş dönüyor.
        stockView.Quantity.Should().Be(-1);
        stockView.OrderId.Should().BeNull();
        ownerView.OrderId.Should().Be(orderId);
    }

    private async Task<Guid> AddSaleAsync(Guid customerId, Guid productId)
    {
        // Satış hareketleri yalnız WPF senkronundan doğuyor; panelden yazmanın
        // yolu yok, o yüzden satır doğrudan kuruluyor.
        var orderId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var licenseId = db.Licenses.First(l => l.CustomerId == customerId).Id;
            db.StockMovements.Add(new StockMovement
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = productId,
                Quantity = -1, Reason = StockMovementReason.Sale, OrderId = orderId,
                OccurredAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        return orderId;
    }

    private sealed record MovementView(Guid Id, int Quantity, Guid? OrderId);

    private static async Task<MovementView> ReadMovementAsync(HttpClient client, Guid productId)
    {
        var resp = await client.GetAsync($"/api/panel/stock/movements?productId={productId}");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await resp.Content.ReadFromJsonAsync<List<MovementView>>())!.Single();
    }

    [Fact]
    public async Task Stock_operator_cannot_write_a_cost()
    {
        var owner = await SeedOwnerAsync();
        var stock = await OperatorClientAsync(owner, "stock");

        var resp = await CreateProductAsync(stock, "Maliyet yazmaya kalkış", cost: 100m);

        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        // "section-forbidden" değil: uç açık, yasak olan yalnız bu alan.
        (await TitleAsync(resp)).Should().Be("cost-forbidden");
    }

    [Fact]
    public async Task Stock_operator_round_trip_does_not_wipe_the_cost()
    {
        var owner = await SeedOwnerAsync();
        var stock = await OperatorClientAsync(owner, "stock");

        var created = await CreateProductAsync(owner, "Adı düzeltilecek", cost: 100m);
        var id = (await created.Content.ReadFromJsonAsync<ProductCostView>())!.Id;

        // Maliyeti göremeyen panel alanı gövdeye hiç koymaz; eksik alan "sil" demek DEĞİL.
        var put = await stock.PutAsJsonAsync($"/api/panel/products/{id}",
            new { name = "Adı düzeltildi", defaultPrice = 250m });
        put.StatusCode.Should().Be(HttpStatusCode.OK);

        var ownerView = await ReadProductAsync(owner, id);
        ownerView.Name.Should().Be("Adı düzeltildi");
        ownerView.Cost.Should().Be(100m);
    }

    private static Task<HttpResponseMessage> PutProductAsync(HttpClient client, Guid id, object body)
        => client.PutAsJsonAsync($"/api/panel/products/{id}", body);

    private static async Task SetPermissionsAsync(
        HttpClient owner, Guid operatorId, PanelSection expected, PanelSection permissions)
    {
        var resp = await owner.PutAsJsonAsync($"/api/panel/operators/{operatorId}/permissions", new
        {
            permissions = PanelSections.Keys(permissions),
            expectedPermissions = PanelSections.Keys(expected),
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>
    /// Ürün maliyeti yalnız <c>reports</c> açık olana görünür; rol değil bölüm belirler. Göçte maliyeti gören
    /// <c>staff</c> rolü, raporu kapalıyken maliyeti ne okur ne yazar ne de açık <c>null</c> ile siler. Alanı hiç
    /// göndermeyen düzenleme ise serbest ve maliyete dokunmaz.
    /// </summary>
    [Fact]
    public async Task RaporKapali_MaliyetOkunmazVeDegismez()
    {
        var owner = await SeedOwnerAsync();
        var login = await LoginOperatorAsync(owner, "staff", PanelSections.Keys(PanelSection.Catalog));
        var staff = WithAccess(login.Token);

        var created = await CreateProductAsync(owner, "Maliyet gizli", cost: 100m);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<ProductCostView>())!.Id;

        var view = await ReadProductAsync(staff, id);
        view.Name.Should().Be("Maliyet gizli");
        view.Cost.Should().BeNull();

        // Sayı, açık null ve negatif değer: hepsi fiyat denetiminden önce aynı alan yasağına düşer.
        foreach (var body in new object[]
                 {
                     new { name = "Ad değişmemeli", defaultPrice = 250m, cost = 5m },
                     new { name = "Ad değişmemeli", defaultPrice = 250m, cost = (decimal?)null },
                     new { name = "Ad değişmemeli", defaultPrice = 250m, cost = -1m },
                 })
        {
            var put = await PutProductAsync(staff, id, body);
            put.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await TitleAsync(put)).Should().Be("cost-forbidden");
        }

        var unchanged = await ReadProductAsync(owner, id);
        unchanged.Name.Should().Be("Maliyet gizli");
        unchanged.Cost.Should().Be(100m);

        // Oluşturmada da alanın varlığı yeter: null bile yasak.
        var createWithNull = await staff.PostAsJsonAsync("/api/panel/products",
            new { name = "Yeni", defaultPrice = 250m, cost = (decimal?)null });
        createWithNull.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await TitleAsync(createWithNull)).Should().Be("cost-forbidden");

        // Alanı göndermeyen düzenleme ad değiştirir, maliyete dokunmaz; yanıt da maliyeti göstermez.
        var rename = await PutProductAsync(staff, id, new { name = "Ad değişti", defaultPrice = 250m });
        rename.StatusCode.Should().Be(HttpStatusCode.OK);
        (await rename.Content.ReadFromJsonAsync<ProductCostView>())!.Cost.Should().BeNull();

        var after = await ReadProductAsync(owner, id);
        after.Name.Should().Be("Ad değişti");
        after.Cost.Should().Be(100m);

        // Arşiv ve geri açma yanıtları da (erken dönüş dahil) maliyeti göstermez.
        foreach (var path in new[] { "archive", "archive", "unarchive", "unarchive" })
        {
            var resp = await staff.PostAsync($"/api/panel/products/{id}/{path}", null);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            (await resp.Content.ReadFromJsonAsync<ProductCostView>())!.Cost.Should().BeNull();
        }

        // Yeni üründe gönderilmeyen maliyet boş başlar.
        var fresh = await staff.PostAsJsonAsync("/api/panel/products", new { name = "Maliyetsiz", defaultPrice = 250m });
        fresh.StatusCode.Should().Be(HttpStatusCode.Created);
        var freshId = (await fresh.Content.ReadFromJsonAsync<ProductCostView>())!.Id;
        (await ReadProductAsync(owner, freshId)).Cost.Should().BeNull();
    }

    /// <summary>
    /// Eksik <c>cost</c> alanı "dokunma", açık <c>null</c> "temizle" demektir. Rapor izni aynı jetonla açılınca
    /// <c>stock</c> rolü de maliyeti görür ve yazar; izin geri çekilince açık formdan gönderilen değer 403 alır ve
    /// hiçbir alan değişmez. Sahip aynı yazma sözleşmesine uyar.
    /// </summary>
    [Fact]
    public async Task Maliyet_EksikAlanIleAcikNullAyrilir()
    {
        var owner = await SeedOwnerAsync();
        var login = await LoginOperatorAsync(owner, "stock", PanelSections.Keys(PanelSection.Catalog));
        var stock = WithAccess(login.Token);

        var created = await CreateProductAsync(owner, "Maliyetli", cost: 100m);
        var id = (await created.Content.ReadFromJsonAsync<ProductCostView>())!.Id;
        (await ReadProductAsync(stock, id)).Cost.Should().BeNull();

        await SetPermissionsAsync(owner, login.OperatorId,
            expected: PanelSection.Catalog, permissions: PanelSection.Catalog | PanelSection.Reports);

        // Aynı jeton, sonraki istek: maliyet görünür ve yalnız ad güncellemesi onu korur.
        (await ReadProductAsync(stock, id)).Cost.Should().Be(100m);
        var rename = await PutProductAsync(stock, id, new { name = "Yalnız ad", defaultPrice = 250m });
        rename.StatusCode.Should().Be(HttpStatusCode.OK);
        (await rename.Content.ReadFromJsonAsync<ProductCostView>())!.Cost.Should().Be(100m);

        var write = await PutProductAsync(stock, id, new { name = "Yalnız ad", defaultPrice = 250m, cost = 75m });
        write.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadProductAsync(owner, id)).Cost.Should().Be(75m);

        var clear = await PutProductAsync(stock, id,
            new { name = "Yalnız ad", defaultPrice = 250m, cost = (decimal?)null });
        clear.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadProductAsync(owner, id)).Cost.Should().BeNull();

        var createWithCost = await CreateProductAsync(stock, "Raporlu yeni", cost: 40m);
        createWithCost.StatusCode.Should().Be(HttpStatusCode.Created);
        (await createWithCost.Content.ReadFromJsonAsync<ProductCostView>())!.Cost.Should().Be(40m);

        // Sahip: eksik alan korur, sayı yazar, açık null temizler.
        var ownerRename = await PutProductAsync(owner, id, new { name = "Sahip adı", defaultPrice = 250m, cost = 60m });
        ownerRename.StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutProductAsync(owner, id, new { name = "Sahip yeni adı", defaultPrice = 250m }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var ownerKept = await ReadProductAsync(owner, id);
        ownerKept.Name.Should().Be("Sahip yeni adı");
        ownerKept.Cost.Should().Be(60m);
        (await PutProductAsync(owner, id, new { name = "Sahip yeni adı", defaultPrice = 250m, cost = (decimal?)null }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadProductAsync(owner, id)).Cost.Should().BeNull();

        // İzin geri çekilir: açık formdaki değer artık yasak, ad da değişmez.
        (await PutProductAsync(owner, id, new { name = "Son ad", defaultPrice = 250m, cost = 90m }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        await SetPermissionsAsync(owner, login.OperatorId,
            expected: PanelSection.Catalog | PanelSection.Reports, permissions: PanelSection.Catalog);

        var stale = await PutProductAsync(stock, id, new { name = "Eski formdan", defaultPrice = 300m, cost = 90m });
        stale.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await TitleAsync(stale)).Should().Be("cost-forbidden");
        var final = await ReadProductAsync(owner, id);
        final.Name.Should().Be("Son ad");
        final.Cost.Should().Be(90m);
        (await ReadProductAsync(stock, id)).Cost.Should().BeNull();
    }
}
