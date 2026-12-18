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
/// Y11: katalog ve stok ekranlarının paylaştığı üç ürün okuması (<c>GET /api/panel/products</c>,
/// <c>GET /api/panel/products/{id}</c>, <c>GET /api/panel/products/{id}/broadcast-codes</c>) istenen görünümü
/// <c>view</c> ile söyler. Sunucu tam o görünümün iznini arar; kapalı görünüm 403, eksik, geçersiz veya tekrarlı
/// <c>view</c> 400 alır. Stok görünümü fiyat, barkod, raf, kategori, fotoğraf galerisi ve maliyet taşımaz; katalog
/// görünümü yayın kodlarının yalnız sayısını alır. Hareket dökümündeki sipariş bağı rolden değil <c>orders</c>
/// izninden gelir. Yeni dar projeksiyonların SQL çevirisi InMemory'de kanıtlanamaz: gerçek SQL Server.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelProductAccessTests(SqlServerContainerFixture sql)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly string[] StockRowFields =
        ["id", "code", "name", "coverUrl", "variantCount", "hasBroadcastCode"];

    private static readonly string[] StockProductFields =
        ["id", "code", "name", "isArchived", "axis1Name", "axis1Role", "axis2Name", "axis2Role", "variants"];

    private static readonly string[] StockVariantFields = ["id", "axis1Value", "axis2Value", "isActive"];

    private sealed record Member(Guid Id, HttpClient Client);
    private sealed record OperatorBody(Guid Id);
    private sealed record LoginBody(string Token);

    private sealed record Shop(ApiFactory Factory, HttpClient Owner, Guid CustomerId, Guid LicenseId);

    private sealed class Factory(string connection) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };
    }

    /// <summary>
    /// Yalnız stok bölümü: ikinci sayfa, eksenler, yayın kodu geçmişi ve sayım çalışır; ürünü değiştiremez,
    /// katalog görünümünü okuyamaz. Hareketin sipariş bağı <c>staff</c> rolüne rağmen gizlidir ve aynı jetonla
    /// <c>orders</c> açılınca görünür. Yalnız katalog kod sayısını okur, kod yazamaz, stok hareketi açamaz.
    /// </summary>
    [Fact]
    public async Task StokTekBasina_ListedenSayima_KatalogYazamaz()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        var shop = await OpenShopAsync(factory);
        var product = await CreateTwoAxisProductAsync(shop.Owner, "Ana ürün");
        await CreateAxislessProductAsync(shop.Owner, "İkinci");
        await CreateAxislessProductAsync(shop.Owner, "Üçüncü");
        await SetCodeAsync(shop.Owner, product, "Siyah", NewCode());
        await SetCodeAsync(shop.Owner, product, "Siyah", NewCode());
        var orderId = await AddSaleAsync(factory, shop.LicenseId, product);

        var stock = await InviteAsync(factory, shop.Owner, OperatorRoles.Staff, PanelSection.Stock);
        var catalog = await InviteAsync(factory, shop.Owner, OperatorRoles.Staff, PanelSection.Catalog);

        // İkinci sayfa: toplam korunur, satır yalnız stok alanlarını taşır.
        var page = await GetJsonAsync(stock.Client, "/api/panel/products?view=stock&page=2&pageSize=2");
        page.GetProperty("total").GetInt32().Should().Be(3);
        var row = page.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        FieldsOf(row).Should().BeEquivalentTo(StockRowFields);
        var first = await GetJsonAsync(stock.Client, "/api/panel/products?view=stock&page=1&pageSize=2");
        first.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetGuid())
            .Should().Contain(product).And.NotContain(row.GetProperty("id").GetGuid());

        // Eksenler ayrıntıdan gelir.
        var detail = await GetJsonAsync(stock.Client, $"/api/panel/products/{product}?view=stock");
        FieldsOf(detail).Should().BeEquivalentTo(StockProductFields);
        detail.GetProperty("axis1Name").GetString().Should().Be("Renk");
        detail.GetProperty("axis1Role").GetInt32().Should().Be((int)AxisRole.Seller);
        detail.GetProperty("axis2Name").GetString().Should().Be("Beden");
        detail.GetProperty("axis2Role").GetInt32().Should().Be((int)AxisRole.Viewer);
        var variants = detail.GetProperty("variants").EnumerateArray().ToArray();
        variants.Should().HaveCount(2);
        foreach (var variant in variants) FieldsOf(variant).Should().BeEquivalentTo(StockVariantFields);
        variants.Select(v => v.GetProperty("axis2Value").GetString()).Should().BeEquivalentTo("M", "L");

        // Yayın kodu geçmişi: güncel ve emekli ayrı; stok kodu da yazabilir.
        var history = await GetJsonAsync(stock.Client, $"/api/panel/products/{product}/broadcast-codes?view=stock");
        history.ValueKind.Should().Be(JsonValueKind.Array);
        history.EnumerateArray().Select(c => c.GetProperty("isCurrent").GetBoolean())
            .Should().BeEquivalentTo([true, false]);
        (await SetCodeRawAsync(stock.Client, product, "Siyah", NewCode())).StatusCode.Should().Be(HttpStatusCode.OK);

        // Sayım: görüntüden sürüm, sonra yazım.
        var image = await GetJsonAsync(stock.Client, $"/api/panel/stock/count-context?productId={product}");
        var count = await stock.Client.PostAsJsonAsync("/api/panel/stock/counts", new
        {
            productId = product, productVariantId = variants[0].GetProperty("id").GetGuid(), countedQuantity = 4,
            expectedVersion = image.GetProperty("version").GetString(),
        });
        count.StatusCode.Should().BeOneOf(HttpStatusCode.Created, HttpStatusCode.OK);

        // Sipariş bağı: staff rolü bunu artık açmaz, yalnız orders izni açar.
        (await MovementOrderIdsAsync(stock.Client, product)).Should().OnlyContain(id => id == null);

        // Ürünü değiştiremez, katalog görünümünü okuyamaz.
        await ExpectForbiddenAsync(await stock.Client.PutAsJsonAsync($"/api/panel/products/{product}",
            new { name = "Değişmemeli", defaultPrice = 1m }));
        await ExpectForbiddenAsync(await stock.Client.PostAsJsonAsync("/api/panel/products",
            new { name = "Açılmamalı", defaultPrice = 1m }));
        await ExpectForbiddenAsync(await stock.Client.GetAsync("/api/panel/products?view=catalog"));
        await ExpectForbiddenAsync(await stock.Client.GetAsync($"/api/panel/products/{product}?view=catalog"));
        await ExpectForbiddenAsync(await stock.Client.GetAsync($"/api/panel/products/{product}/broadcast-codes?view=catalog"));
        (await GetJsonAsync(shop.Owner, $"/api/panel/products/{product}")).GetProperty("name").GetString()
            .Should().Be("Ana ürün");

        await SetPermissionsAsync(shop.Owner, stock.Id, PanelSection.Stock, PanelSection.Stock | PanelSection.Orders);
        (await MovementOrderIdsAsync(stock.Client, product)).Should().Contain(orderId);

        // Yalnız katalog: kod sayısı (emekliler dahil) var; kod yazımı ve stok okuması yok.
        var codes = await GetJsonAsync(catalog.Client, $"/api/panel/products/{product}/broadcast-codes?view=catalog");
        FieldsOf(codes).Should().BeEquivalentTo("count");
        codes.GetProperty("count").GetInt32().Should().Be(3);
        await ExpectForbiddenAsync(await SetCodeRawAsync(catalog.Client, product, "Siyah", NewCode()));
        await ExpectForbiddenAsync(await catalog.Client.GetAsync($"/api/panel/stock/movements?productId={product}"));
        await ExpectForbiddenAsync(await catalog.Client.GetAsync($"/api/panel/stock/count-context?productId={product}"));
        await ExpectForbiddenAsync(await catalog.Client.GetAsync($"/api/panel/products/{product}/broadcast-codes?view=stock"));
    }

    /// <summary>
    /// Katalog kapanınca aynı oturum stok görünümüyle listeyi ve ayrıntıyı okumaya devam eder. Rapor izni açık
    /// olsa bile stok görünümünde fiyat, barkod, raf, kategori, fotoğraf galerisi ve maliyet yoktur; listedeki
    /// kapak kalır. Stok görünümünde arşiv ve kategori seçimi kapsamı genişletmez; katalog görünümü 403.
    /// </summary>
    [Fact]
    public async Task YalnizStok_KatalogKapanincaUrunOkunur()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        var shop = await OpenShopAsync(factory);
        var category = await CreateCategoryAsync(shop.Owner, "Raf A");
        var product = await CreateTwoAxisProductAsync(shop.Owner, "Kapaklı", cost: 40m, categoryId: category, shelf: "R1");
        await AddPhotoAsync(factory, shop.LicenseId, product);
        var archived = await CreateAxislessProductAsync(shop.Owner, "Arşivde", categoryId: category);
        (await shop.Owner.PostAsync($"/api/panel/products/{archived}/archive", null))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var all = PanelSection.Catalog | PanelSection.Stock | PanelSection.Reports;
        var member = await InviteAsync(factory, shop.Owner, OperatorRoles.Staff, all);
        var before = await GetJsonAsync(member.Client, $"/api/panel/products/{product}?view=catalog");
        before.GetProperty("cost").GetDecimal().Should().Be(40m);
        before.GetProperty("photos").GetArrayLength().Should().Be(1);

        await SetPermissionsAsync(shop.Owner, member.Id, all, PanelSection.Stock | PanelSection.Reports);

        using var listResp = await member.Client.GetAsync("/api/panel/products?view=stock");
        listResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (listResp.Headers.CacheControl?.NoStore ?? false).Should().BeTrue("görünüm yanıtı saklanmaz");
        var list = await listResp.Content.ReadFromJsonAsync<JsonElement>(Web);
        list.GetProperty("total").GetInt32().Should().Be(1, "arşivdeki ürün stok listesine girmez");
        var row = list.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        FieldsOf(row).Should().BeEquivalentTo(StockRowFields);
        row.GetProperty("coverUrl").GetString().Should().NotBeNullOrEmpty();
        row.GetProperty("variantCount").GetInt32().Should().Be(2);

        // Arşiv ve kategori seçimi stok görünümünde kapsamı açmaz; kategori kimliği sorgulanmaz.
        var widened = await GetJsonAsync(member.Client,
            $"/api/panel/products?view=stock&includeArchived=true&categoryId={Guid.NewGuid()}");
        widened.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetGuid())
            .Should().Equal(product);

        using var detailResp = await member.Client.GetAsync($"/api/panel/products/{product}?view=stock");
        detailResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (detailResp.Headers.CacheControl?.NoStore ?? false).Should().BeTrue("görünüm yanıtı saklanmaz");
        var detail = await detailResp.Content.ReadFromJsonAsync<JsonElement>(Web);
        FieldsOf(detail).Should().BeEquivalentTo(StockProductFields);
        detail.GetProperty("name").GetString().Should().Be("Kapaklı");
        detail.GetProperty("isArchived").GetBoolean().Should().BeFalse();
        foreach (var variant in detail.GetProperty("variants").EnumerateArray())
            FieldsOf(variant).Should().BeEquivalentTo(StockVariantFields);
        var raw = await detailResp.Content.ReadAsStringAsync();
        foreach (var hidden in new[] { "defaultPrice", "cost", "barcode", "photos", "shelfLocation", "categoryId" })
            raw.Should().NotContain($"\"{hidden}\"");

        (await GetJsonAsync(member.Client, $"/api/panel/products/{archived}?view=stock"))
            .GetProperty("isArchived").GetBoolean().Should().BeTrue();

        await ExpectForbiddenAsync(await member.Client.GetAsync("/api/panel/products?view=catalog"));
        await ExpectForbiddenAsync(await member.Client.GetAsync($"/api/panel/products/{product}?view=catalog"));
    }

    /// <summary>
    /// İki izinle <c>view=stock</c> kod dizisini, <c>view=catalog</c> yalnız sayı nesnesini alır. Stok kapanınca
    /// ilki 403, ikincisi 200; katalog kapanınca tersi. Üç GET'te eksik, geçersiz veya tekrarlı <c>view</c> 400.
    /// Sahip ve kutucukları açılmamış lisansın elemanı <c>view</c> olmadan mevcut yanıtı alır; <c>reports</c> tek
    /// başına üç okumayı da açmaz.
    /// </summary>
    [Fact]
    public async Task KodGorunumu_StokKapanincaDiziSayiyaDonusmez()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        var shop = await OpenShopAsync(factory);
        var product = await CreateTwoAxisProductAsync(shop.Owner, "Kodlu");
        await SetCodeAsync(shop.Owner, product, "Siyah", NewCode());
        await SetCodeAsync(shop.Owner, product, "Siyah", NewCode());
        var codes = $"/api/panel/products/{product}/broadcast-codes";

        var both = PanelSection.Catalog | PanelSection.Stock;
        var member = await InviteAsync(factory, shop.Owner, OperatorRoles.Staff, both);
        (await GetJsonAsync(member.Client, $"{codes}?view=stock")).GetArrayLength().Should().Be(2);
        var counted = await GetJsonAsync(member.Client, $"{codes}?view=catalog");
        counted.ValueKind.Should().Be(JsonValueKind.Object);
        FieldsOf(counted).Should().BeEquivalentTo("count");
        counted.GetProperty("count").GetInt32().Should().Be(2);

        await SetPermissionsAsync(shop.Owner, member.Id, both, PanelSection.Catalog);
        await ExpectForbiddenAsync(await member.Client.GetAsync($"{codes}?view=stock"));
        (await GetJsonAsync(member.Client, $"{codes}?view=catalog")).GetProperty("count").GetInt32().Should().Be(2);

        await SetPermissionsAsync(shop.Owner, member.Id, PanelSection.Catalog, PanelSection.Stock);
        (await GetJsonAsync(member.Client, $"{codes}?view=stock")).ValueKind.Should().Be(JsonValueKind.Array);
        await ExpectForbiddenAsync(await member.Client.GetAsync($"{codes}?view=catalog"));

        // Eksik, geçersiz veya tekrarlı görünüm: izinli uçta 400, hiçbir gövde dönmez.
        await SetPermissionsAsync(shop.Owner, member.Id, PanelSection.Stock, both);
        string[] paths = ["/api/panel/products", $"/api/panel/products/{product}", codes];
        string[] badQueries =
            ["", "?view=", "?view=reports", "?view=Stock", "?view=stock,catalog", "?view=all",
             "?view=stock&view=stock", "?view=stock&view=catalog", "?view=returns"];
        foreach (var path in paths)
        foreach (var query in badQueries)
        {
            using var resp = await member.Client.GetAsync(path + query);
            resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, path + query);
            (await TitleAsync(resp)).Should().Be(PanelAccess.InvalidViewTitle, path + query);
        }

        // Sahip: view yoksa mevcut tam yanıt, varsa istenen görünüm, bozuksa 400.
        var ownerList = await GetJsonAsync(shop.Owner, "/api/panel/products");
        FieldsOf(ownerList.GetProperty("items")[0]).Should().Contain(["defaultPrice", "categoryId", "updatedAt"]);
        FieldsOf(await GetJsonAsync(shop.Owner, $"/api/panel/products/{product}")).Should().Contain("photos");
        (await GetJsonAsync(shop.Owner, codes)).ValueKind.Should().Be(JsonValueKind.Array);
        FieldsOf((await GetJsonAsync(shop.Owner, "/api/panel/products?view=stock")).GetProperty("items")[0])
            .Should().BeEquivalentTo(StockRowFields);
        FieldsOf(await GetJsonAsync(shop.Owner, $"{codes}?view=catalog")).Should().BeEquivalentTo("count");
        using (var ownerBad = await shop.Owner.GetAsync("/api/panel/products?view=stock&view=catalog"))
            ownerBad.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Kutucukları açılmamış lisansın elemanı (eski panel, başlıksız): view olmadan mevcut yanıt sürer.
        var (legacyOwner, legacyCustomer, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var legacyLicense = await AddLicenseAsync(factory, legacyCustomer);
        var legacyProduct = await CreateTwoAxisProductAsync(legacyOwner, "Eski panel");
        using var legacy = await SeedLegacyOperatorAsync(factory, legacyLicense, both);
        FieldsOf((await GetJsonAsync(legacy, "/api/panel/products")).GetProperty("items")[0])
            .Should().Contain("defaultPrice");
        FieldsOf(await GetJsonAsync(legacy, $"/api/panel/products/{legacyProduct}")).Should().Contain("photos");
        (await GetJsonAsync(legacy, $"/api/panel/products/{legacyProduct}/broadcast-codes"))
            .ValueKind.Should().Be(JsonValueKind.Array);

        // Rapor tek başına üç okumayı açmaz, hangi görünüm istenirse istensin.
        await SetPermissionsAsync(shop.Owner, member.Id, both, PanelSection.Reports);
        foreach (var path in paths)
        foreach (var query in new[] { "?view=stock", "?view=catalog", "" })
            await ExpectForbiddenAsync(await member.Client.GetAsync(path + query));
    }

    // ---- kurulum ----

    private static async Task<Shop> OpenShopAsync(ApiFactory factory)
    {
        using (var scope = factory.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var licenseId = await AddLicenseAsync(factory, customerId);
        return new Shop(factory, owner, customerId, licenseId);
    }

    private static async Task<Guid> AddLicenseAsync(ApiFactory factory, Guid customerId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}",
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = DateTimeOffset.UtcNow.AddDays(-1),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    /// <summary>Davetle açık seçim: lisansın kutucukları açılır, eleman güncel panel başlığıyla giriş yapar.</summary>
    private static async Task<Member> InviteAsync(ApiFactory factory, HttpClient owner, string role, PanelSection sections)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var password = $"pwd-{Guid.NewGuid():N}";
        using var invite = await owner.PostAsJsonAsync("/api/panel/operators",
            new { email, name = "Ekip", password, role, permissions = PanelSections.Keys(sections) });
        var raw = await invite.Content.ReadAsStringAsync();
        invite.StatusCode.Should().Be(HttpStatusCode.Created, raw);
        var id = JsonSerializer.Deserialize<OperatorBody>(raw, Web)!.Id;

        var client = factory.CreateClient().WithCurrentPanel();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password });
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
        var token = (await login.Content.ReadFromJsonAsync<LoginBody>(Web))!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new Member(id, client);
    }

    /// <summary>Göçte maskesi yazılmış ama lisansı henüz açılmamış eleman; eski panel gibi başlıksız giriş yapar.</summary>
    private static async Task<HttpClient> SeedLegacyOperatorAsync(ApiFactory factory, Guid licenseId, PanelSection mask)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var password = $"pwd-{Guid.NewGuid():N}";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, Email = email, Name = "Ekip",
                PasswordHash = hasher.Hash(password), Role = OperatorRoles.Stock, SectionMask = (int)mask,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
            (await db.Licenses.Where(l => l.Id == licenseId).Select(l => l.OperatorSectionsEnabledAt).SingleAsync())
                .Should().BeNull();
        }

        var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password });
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
        var token = (await login.Content.ReadFromJsonAsync<LoginBody>(Web))!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task SetPermissionsAsync(
        HttpClient owner, Guid operatorId, PanelSection expected, PanelSection permissions)
    {
        using var resp = await owner.PutAsJsonAsync($"/api/panel/operators/{operatorId}/permissions", new
        {
            permissions = PanelSections.Keys(permissions),
            expectedPermissions = PanelSections.Keys(expected),
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    private static async Task<Guid> CreateCategoryAsync(HttpClient owner, string name)
    {
        using var resp = await owner.PostAsJsonAsync("/api/panel/categories", new { name });
        resp.StatusCode.Should().Be(HttpStatusCode.Created, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("id").GetGuid();
    }

    /// <summary>"Renk" satıcı, "Beden" izleyici ekseni; altında Siyah/M ve Siyah/L.</summary>
    private static async Task<Guid> CreateTwoAxisProductAsync(
        HttpClient owner, string name, decimal? cost = null, Guid? categoryId = null, string? shelf = null)
    {
        using var created = await owner.PostAsJsonAsync("/api/panel/products", new
        {
            name, defaultPrice = 100m, cost, categoryId, shelfLocation = shelf,
            axis1Name = "Renk", axis1Role = (int)AxisRole.Seller,
            axis2Name = "Beden", axis2Role = (int)AxisRole.Viewer,
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("id").GetGuid();
        foreach (var size in new[] { "M", "L" })
        {
            using var variant = await owner.PostAsJsonAsync($"/api/panel/products/{id}/variants",
                new { axis1Value = "Siyah", axis2Value = size, isActive = true });
            variant.StatusCode.Should().Be(HttpStatusCode.Created, await variant.Content.ReadAsStringAsync());
        }

        return id;
    }

    private static async Task<Guid> CreateAxislessProductAsync(HttpClient owner, string name, Guid? categoryId = null)
    {
        using var created = await owner.PostAsJsonAsync("/api/panel/products",
            new { name, defaultPrice = 100m, categoryId });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("id").GetGuid();
    }

    private static string NewCode() => "K" + Guid.NewGuid().ToString("N")[..6];

    private static Task<HttpResponseMessage> SetCodeRawAsync(HttpClient client, Guid product, string seller, string code)
        => client.PutAsJsonAsync($"/api/panel/products/{product}/broadcast-codes",
            new { sellerAxisValue = seller, code });

    private static async Task SetCodeAsync(HttpClient owner, Guid product, string seller, string code)
    {
        using var resp = await SetCodeRawAsync(owner, product, seller, code);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    /// <summary>Kapak için kovaya hiç gitmeyen fotoğraf satırı; imzalı adresi sahte depo üretir.</summary>
    private static async Task AddPhotoAsync(ApiFactory factory, Guid licenseId, Guid productId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.ProductPhotos.Add(new ProductPhoto
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = productId,
            ObjectKey = $"products/{productId:N}/{Guid.NewGuid():N}.jpg", ContentType = "image/jpeg",
            SizeBytes = 1024, Width = 10, Height = 10, SortOrder = 0, CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>Satış hareketi yalnız WPF senkronundan doğar; panelden yazma yolu olmadığı için satır doğrudan kurulur.</summary>
    private static async Task<Guid> AddSaleAsync(ApiFactory factory, Guid licenseId, Guid productId)
    {
        var orderId = Guid.NewGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.StockMovements.Add(new StockMovement
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = productId,
            Quantity = -1, Reason = StockMovementReason.Sale, OrderId = orderId,
            OccurredAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return orderId;
    }

    private static async Task<List<Guid?>> MovementOrderIdsAsync(HttpClient client, Guid productId)
    {
        var rows = await GetJsonAsync(client, $"/api/panel/stock/movements?productId={productId}");
        return rows.EnumerateArray()
            .Select(r => r.GetProperty("orderId").ValueKind == JsonValueKind.Null
                ? (Guid?)null
                : r.GetProperty("orderId").GetGuid())
            .ToList();
    }

    // ---- yanıt ----

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var resp = await client.GetAsync(path);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{path}: {raw}");
        return JsonSerializer.Deserialize<JsonElement>(raw, Web);
    }

    private static IEnumerable<string> FieldsOf(JsonElement element)
        => element.EnumerateObject().Select(p => p.Name).ToList();

    private static async Task<string?> TitleAsync(HttpResponseMessage resp)
    {
        var raw = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }

    private static async Task ExpectForbiddenAsync(HttpResponseMessage resp)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{resp.RequestMessage?.RequestUri}: {raw}");
            (await TitleAsync(resp)).Should().Be(PanelAccessFilter.SectionForbiddenTitle);
        }
    }
}
