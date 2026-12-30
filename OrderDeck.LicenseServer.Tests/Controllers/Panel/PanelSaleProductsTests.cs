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
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// D12 (plan 2026-12-18): müşteri kartının "Ürün ekle" araması (<c>GET api/panel/customers/{customerId}/sale-products</c>).
/// Eşleşme katalog listesiyle aynı kuraldır (<c>ProductSearch.MatchAsync</c>: normalleştirilmiş ad, SK kodu, tam varyant
/// barkodu, canlı ürün barkodu). Yanıt satışın ihtiyacı kadar dardır: maliyet, raf, kategori ve barkod yok; arşivli ürün ve pasif varyant
/// yok; eksensiz üründe varyant dizisi boş. Arama müşterinin lisansıyla sınırlıdır. Uç yalnız <c>orders</c> ister;
/// katalog ve stok listesinin <c>view</c> kuralı bu uca uygulanmaz. Eşleşmenin ve dar projeksiyonun SQL çevirisi
/// InMemory'de kanıtlanamaz: gerçek SQL Server, her senaryoda ayrı veritabanı.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class PanelSaleProductsTests(SqlServerContainerFixture sql)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);

    private static readonly string[] ProductFields =
        ["id", "code", "name", "price", "coverUrl", "axis1Name", "axis2Name", "variants", "matchedVariantId"];

    private static readonly string[] VariantFields = ["id", "axis1Value", "axis2Value"];

    private sealed class Factory(string connection) : RelationalApiFactory(connection)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = OperatorPanelTestKit.MinPanel };
    }

    /// <summary>
    /// SK kodu, Türkçe harfli ad ve tam varyant barkodu aynı ürünü bulur; barkod eşleşmesinde <c>matchedVariantId</c>
    /// o varyanttır. Arşivli ürün ve pasif varyant gelmez (pasif varyantın barkodu ürünü bulsa da varyant seçilmez).
    /// Eksensiz üründe varyant dizisi boştur. Yanıtta maliyet, raf, kategori ve barkod alanı yoktur; kapak adresi katalog
    /// listesindekiyle aynıdır. Aynı hesabın öbür lisansındaki ve yabancı hesaptaki ürün gelmez. İki karakterden kısa
    /// sorgu 400, sonuç en çok 20. Sahip ve yalnız <c>orders</c> 200; yalnız <c>catalog</c>, yalnız <c>stock</c> ve ikisi
    /// birlikte 403 <c>section-forbidden</c>. Başka hesabın müşterisi 404, eşitlenmemiş müşteri 409, anonim 401.
    /// </summary>
    [Fact]
    public async Task SatisAramasi_KodAdBarkod_DarAlan()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        ExpectSqlServer(factory);
        var (owner, account, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        // Hesabın ilk lisansı (sahibin varsayılanı) öbür lisans; müşteri sonraki lisansta. Arama sahibin varsayılan
        // lisansını değil müşterinin lisansını kullanmalı.
        var sibling = await AddLicenseAsync(factory, account, T0.AddDays(-2));
        var license = await AddLicenseAsync(factory, account, T0.AddDays(-1));
        var customer = await AddProjectionAsync(factory, license);
        var (_, foreignAccount, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var foreignLicense = await AddLicenseAsync(factory, foreignAccount, T0.AddDays(-1));
        var foreignCustomer = await AddProjectionAsync(factory, foreignLicense);

        var category = await AddCategoryAsync(factory, license);
        var shelf = $"raf-{Guid.NewGuid():N}";
        var cardigan = NewProduct(license, "SK00101", "Kırmızı Örgü Hırka", 450.50m, axis1: "Beden", shape: p =>
        {
            p.CategoryId = category;
            p.Cost = 123.45m;
            p.ShelfLocation = shelf;
        });
        var small = NewVariant(cardigan, "S");
        var medium = NewVariant(cardigan, "M");
        var large = NewVariant(cardigan, "L", active: false);
        var shawl = NewProduct(license, "SK00102", "İpek Şal", 200m);
        var shawlVariant = NewVariant(shawl, null);
        var archived = NewProduct(license, "SK00103", "Kırmızı Örgü Hırka eski", 300m, shape: p => p.IsArchived = true);
        var archivedVariant = NewVariant(archived, null);
        var siblingProduct = NewProduct(sibling, "SK00101", "Kırmızı Örgü Hırka", 450.50m);
        var siblingVariant = NewVariant(siblingProduct, null);
        var foreignProduct = NewProduct(foreignLicense, "SK00101", "Kırmızı Örgü Hırka", 450.50m);
        var foreignVariant = NewVariant(foreignProduct, null);
        var bulk = Enumerable.Range(0, 25)
            .Select(i => NewProduct(license, $"SK002{i:00}", $"Toplu ürün {i:00}", 10m + i))
            .ToList();
        var coverKey = $"{license:N}/products/{cardigan.Id:N}/{Guid.NewGuid():N}.img";
        await WithDbAsync(factory, db =>
        {
            db.Products.AddRange(new[] { cardigan, shawl, archived, siblingProduct, foreignProduct }.Concat(bulk));
            db.ProductVariants.AddRange(
                small, medium, large, shawlVariant, archivedVariant, siblingVariant, foreignVariant);
            db.ProductPhotos.AddRange(
                NewPhoto(cardigan, $"{license:N}/products/{cardigan.Id:N}/{Guid.NewGuid():N}.img", sortOrder: 1),
                NewPhoto(cardigan, coverKey, sortOrder: 0));
            return Task.CompletedTask;
        });

        var ordersOnly = await OperatorClientAsync(factory, license, PanelSection.Orders);
        var catalogOnly = await OperatorClientAsync(factory, license, PanelSection.Catalog);

        foreach (var client in new[] { owner, ordersOnly })
        {
            // SK kodu: tam ürün, satış alanlarıyla; pasif varyant listede yok, sıra beden kuralına göre.
            var (byCode, raw) = await SearchAsync(client, customer, "SK00101");
            var hit = byCode.Should().ContainSingle("öbür lisansın ve yabancı hesabın aynı kodu gelmez").Subject;
            FieldsOf(hit).Should().BeEquivalentTo(ProductFields);
            hit.GetProperty("id").GetGuid().Should().Be(cardigan.Id);
            hit.GetProperty("code").GetString().Should().Be("SK00101");
            hit.GetProperty("name").GetString().Should().Be("Kırmızı Örgü Hırka");
            hit.GetProperty("price").GetDecimal().Should().Be(450.50m);
            hit.GetProperty("coverUrl").GetString().Should().Contain(coverKey, "kapak en küçük sıradaki fotoğraf");
            hit.GetProperty("axis1Name").GetString().Should().Be("Beden");
            hit.GetProperty("axis2Name").ValueKind.Should().Be(JsonValueKind.Null);
            hit.GetProperty("matchedVariantId").ValueKind.Should().Be(JsonValueKind.Null);
            var variants = hit.GetProperty("variants").EnumerateArray().ToList();
            foreach (var variant in variants) FieldsOf(variant).Should().BeEquivalentTo(VariantFields);
            variants.Select(v => v.GetProperty("id").GetGuid()).Should().Equal(small.Id, medium.Id);
            variants.Select(v => v.GetProperty("axis1Value").GetString()).Should().Equal("S", "M");
            variants.Should().OnlyContain(v => v.GetProperty("axis2Value").ValueKind == JsonValueKind.Null);

            // Ham yanıtta maliyet, raf, kategori ve barkod yok: ne alan adı ne değeri.
            foreach (var hidden in new[] { "cost", "shelf", "category", "barcode" })
                raw.Should().NotContainEquivalentOf($"\"{hidden}", hidden);
            raw.Should().NotContain("123.45").And.NotContain(shelf).And.NotContain(category.ToString());
            foreach (var barcode in new[] { small.Barcode, medium.Barcode, large.Barcode })
                raw.Should().NotContain(barcode);

            // Türkçe harfli ad aynı ürünü bulur; arşivli ad eşi, öbür lisans ve yabancı hesap gelmez.
            var (byName, _) = await SearchAsync(client, customer, "kırmızı örgü");
            byName.Select(p => p.GetProperty("id").GetGuid()).Should().Equal(cardigan.Id);
            var (folded, _) = await SearchAsync(client, customer, "KIRMIZI ORGU HIRKA");
            folded.Select(p => p.GetProperty("id").GetGuid()).Should().Equal(cardigan.Id);

            // Tam varyant barkodu ürünü bulur ve o varyantı seçer.
            var (byBarcode, _) = await SearchAsync(client, customer, medium.Barcode);
            var scanned = byBarcode.Should().ContainSingle().Subject;
            scanned.GetProperty("id").GetGuid().Should().Be(cardigan.Id);
            scanned.GetProperty("matchedVariantId").GetGuid().Should().Be(medium.Id);
            scanned.GetProperty("variants").EnumerateArray().Select(v => v.GetProperty("id").GetGuid())
                .Should().Equal(small.Id, medium.Id);

            // Pasif varyantın barkodu: ürün aynı kuralla bulunur ama pasif varyant ne listede ne seçili.
            var (byInactive, _) = await SearchAsync(client, customer, large.Barcode);
            var inactiveHit = byInactive.Should().ContainSingle().Subject;
            inactiveHit.GetProperty("matchedVariantId").ValueKind.Should().Be(JsonValueKind.Null);
            inactiveHit.GetProperty("variants").EnumerateArray().Select(v => v.GetProperty("id").GetGuid())
                .Should().Equal(small.Id, medium.Id);

            // Eksensiz ürün: varyant dizisi boş, barkodla bulunsa da varyant seçilmez.
            foreach (var term in new[] { "ipek şal", shawlVariant.Barcode })
            {
                var (axisless, _) = await SearchAsync(client, customer, term);
                var only = axisless.Should().ContainSingle(term).Subject;
                only.GetProperty("id").GetGuid().Should().Be(shawl.Id);
                only.GetProperty("variants").GetArrayLength().Should().Be(0, term);
                only.GetProperty("matchedVariantId").ValueKind.Should().Be(JsonValueKind.Null, term);
                only.GetProperty("coverUrl").ValueKind.Should().Be(JsonValueKind.Null, "fotoğrafsız ürün");
            }

            // Arşivli ürünün kendi kodu ve barkodu, öbür lisansın ve yabancı hesabın barkodu: sonuç yok.
            foreach (var term in new[] { "SK00103", archivedVariant.Barcode, siblingVariant.Barcode, foreignVariant.Barcode })
            {
                var (none, _) = await SearchAsync(client, customer, term);
                none.Should().BeEmpty(term);
            }

            // En çok 20 sonuç, kod sırasıyla.
            var (many, _) = await SearchAsync(client, customer, "toplu");
            many.Select(p => p.GetProperty("code").GetString())
                .Should().Equal(bulk.Select(p => p.Code).Order(StringComparer.Ordinal).Take(20));

            // İki karakterden kısa (kırpılmış) ya da eksik sorgu 400.
            foreach (var path in new[] { PathOf(customer, "a"), PathOf(customer, " a "), PathOf(customer, null) })
            {
                using var resp = await client.GetAsync(path);
                var body = await resp.Content.ReadAsStringAsync();
                resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{path}: {body}");
            }
        }

        // Kapak adresi katalog listesindekiyle aynı yoldan üretilir (eleman müşterinin lisansına bağlı).
        var listed = await GetJsonAsync(catalogOnly, "/api/panel/products?view=catalog&q=SK00101");
        var listedCover = listed.GetProperty("items").EnumerateArray().Single().GetProperty("coverUrl").GetString();
        var (sale, _) = await SearchAsync(owner, customer, "SK00101");
        sale.Single().GetProperty("coverUrl").GetString().Should().Be(listedCover);

        // Yalnız orders: katalog veya stok izni bu aramayı açmaz.
        foreach (var sections in new[]
                 { PanelSection.Catalog, PanelSection.Stock, PanelSection.Catalog | PanelSection.Stock })
        {
            var denied = sections == PanelSection.Catalog
                ? catalogOnly
                : await OperatorClientAsync(factory, license, sections);
            using var resp = await denied.GetAsync(PathOf(customer, "SK00101"));
            var body = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{sections}: {body}");
            TitleOf(body).Should().Be(PanelAccessFilter.SectionForbiddenTitle, sections.ToString());
        }

        foreach (var client in new[] { owner, ordersOnly })
        {
            using (var resp = await client.GetAsync(PathOf(foreignCustomer, "SK00101")))
                resp.StatusCode.Should().Be(HttpStatusCode.NotFound, "başka hesabın müşterisi");
            using (var resp = await client.GetAsync($"/api/panel/customers/eski-{Guid.NewGuid():N}/sale-products?q=SK00101"))
            {
                var body = await resp.Content.ReadAsStringAsync();
                resp.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
                TitleOf(body).Should().Be("customer-not-synced");
            }
        }

        using (var anonymous = factory.CreateClient())
        using (var resp = await anonymous.GetAsync(PathOf(customer, "SK00101")))
            resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Ürün barkodu (tasarım §5.6): yalnız canlı satır, ham ve tam eşitlik; katalog ve stok listesi ile "Ürün ekle" aynı kural; "Ürün ekle"de
    /// beden seçilmez, çok renkli kart daraltılmaz.</summary>
    [Fact]
    public async Task UrunBarkodu_YalnizCanliSatirlaBulunur_KatalogStokVeUrunEkle()
    {
        await using var factory = new Factory(await sql.CreateDatabaseAsync());
        ExpectSqlServer(factory);
        var (owner, account, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var license = await AddLicenseAsync(factory, account, T0.AddDays(-1));
        var customer = await AddProjectionAsync(factory, license);
        var skirt = NewProduct(license, "SK00201", "Örnek Etek", 300m, axis1: "Renk", shape: p =>
            { p.Axis1Role = AxisRole.Seller; p.Axis2Name = "Beden"; p.Axis2Role = AxisRole.Viewer; });
        var redS = NewVariant(skirt, "Kırmızı"); redS.Axis2Value = "S";
        var redM = NewVariant(skirt, "Kırmızı", active: false); redM.Axis2Value = "M";
        var blueS = NewVariant(skirt, "Mavi"); blueS.Axis2Value = "S";
        var shawl = NewProduct(license, "SK00202", "Örnek Şal", 200m);
        var shawlAuto = NewVariant(shawl, null);
        var archived = NewProduct(license, "SK00204", "Örnek Hırka", 400m, shape: p => p.IsArchived = true);
        ProductTargetBarcode Row(Product p, string name, string? value, int n) => new() { LicenseId = license, ProductId = p.Id,
            SellerAxisName = name, SellerAxisValue = value, Barcode = BarcodeAllocator.Format(n), CreatedAt = T0 };
        // Sayaç lisans başına 1'den başlar: aynı numara aynı hesabın öbür lisansında da canlı. Arama yalnız kendi
        // lisansının satırını okur (iki satır görse 500, öbürünü seçse doğru ürün kaybolur). Öbür lisans sonra verilir;
        // sahibin varsayılanı (ilk lisans) yukarıdaki kalır.
        var sibling = await AddLicenseAsync(factory, account, T0);
        var siblingCustomer = await AddProjectionAsync(factory, sibling);
        var siblingBlouse = NewProduct(sibling, "SK00201", "Örnek Bluz", 250m);
        var siblingAuto = NewVariant(siblingBlouse, null);
        await WithDbAsync(factory, db =>
        {
            db.Products.AddRange(skirt, shawl, archived);
            db.ProductVariants.AddRange(redS, redM, blueS, shawlAuto);
            db.ProductTargetBarcodes.AddRange(Row(skirt, "Renk", "Kırmızı", 41), Row(skirt, "Model", "Kırmızı", 42), Row(skirt, "Renk", "Yeşil", 43),
                Row(skirt, "", null, 45), Row(shawl, "", null, 44), Row(archived, "", null, 46));
            db.Products.Add(siblingBlouse);
            db.ProductVariants.Add(siblingAuto);
            db.ProductTargetBarcodes.Add(new ProductTargetBarcode { LicenseId = sibling, ProductId = siblingBlouse.Id,
                SellerAxisName = "", SellerAxisValue = null, Barcode = BarcodeAllocator.Format(41), CreatedAt = T0 });
            return Task.CompletedTask;
        });
        async Task<Guid[]> IdsAsync(string path) => (await GetJsonAsync(owner, path)).GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToArray();
        string Q(int n) => Uri.EscapeDataString(BarcodeAllocator.Format(n));
        (await IdsAsync($"/api/panel/products?q={Q(41)}")).Should().Equal(skirt.Id);
        foreach (var asleep in new[] { 42, 43, 45 })
            (await IdsAsync($"/api/panel/products?q={Q(asleep)}&includeArchived=true")).Should().BeEmpty("uyuyan ya da yetim satır ürünü getirmez");
        (await IdsAsync($"/api/panel/products?q={Q(44)}")).Should().Equal(shawl.Id);
        (await IdsAsync($"/api/panel/products?q={Q(46)}")).Should().BeEmpty();
        (await IdsAsync($"/api/panel/products?q={Q(46)}&includeArchived=true")).Should().Equal(archived.Id);
        (await IdsAsync($"/api/panel/products?view=stock&q={Q(41)}")).Should().Equal(skirt.Id);
        var hit = (await SearchAsync(owner, customer, BarcodeAllocator.Format(41))).Products.Should().ContainSingle().Subject;
        (hit.GetProperty("id").GetGuid(), hit.GetProperty("matchedVariantId").ValueKind).Should().Be((skirt.Id, JsonValueKind.Null));
        hit.GetProperty("variants").EnumerateArray().Select(v => v.GetProperty("id").GetGuid()).Should().Equal(redS.Id, blueS.Id);
        (await SearchAsync(owner, customer, BarcodeAllocator.Format(46))).Products.Should().BeEmpty();
        // Öbür lisansın müşterisinde aynı numara o lisansın ürününü bulur: satır canlı, yalnız kendi lisansında.
        (await SearchAsync(owner, siblingCustomer, BarcodeAllocator.Format(41))).Products
            .Select(p => p.GetProperty("id").GetGuid()).Should().Equal(siblingBlouse.Id);
    }

    // ---- kurulum ----

    private static void ExpectSqlServer(ApiFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Database.IsSqlServer().Should().BeTrue();
    }

    private static async Task WithDbAsync(ApiFactory factory, Func<LicenseDbContext, Task> action)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        await action(db);
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> AddLicenseAsync(ApiFactory factory, Guid account, DateTimeOffset issuedAt)
    {
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = account, LicenseKey = $"key-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 2, IssuedAt = issuedAt, ExpiresAt = now.AddDays(30),
            SalesSyncMode = SalesSyncMode.On, SalesSyncModeChangedAt = now.AddDays(-1),
            OperatorSectionsEnabledAt = now,
        };
        await WithDbAsync(factory, db =>
        {
            db.Licenses.Add(license);
            return Task.CompletedTask;
        });
        return license.Id;
    }

    private static async Task<Guid> AddProjectionAsync(ApiFactory factory, Guid licenseId)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(factory, db =>
        {
            db.WpfCustomerProjections.Add(new WpfCustomerProjection
            {
                Id = id, LicenseId = licenseId, Platform = "instagram", Username = $"@u{Guid.NewGuid():N}"[..14],
                UpdatedAt = T0,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    private static async Task<Guid> AddCategoryAsync(ApiFactory factory, Guid licenseId)
    {
        var id = Guid.NewGuid();
        await WithDbAsync(factory, db =>
        {
            db.Categories.Add(new Category
            {
                Id = id, LicenseId = licenseId, Name = "Giyim", Path = $"/{id:N}/", CreatedAt = T0, UpdatedAt = T0,
            });
            return Task.CompletedTask;
        });
        return id;
    }

    private static Product NewProduct(
        Guid licenseId, string code, string name, decimal price, string? axis1 = null, Action<Product>? shape = null)
    {
        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Code = code, Name = name, DefaultPrice = price,
            Axis1Name = axis1, Axis1Role = axis1 is null ? null : AxisRole.Viewer, CreatedAt = T0, UpdatedAt = T0,
        };
        shape?.Invoke(product);
        return product;
    }

    private static ProductVariant NewVariant(Product product, string? axis1Value, bool active = true) => new()
    {
        Id = Guid.NewGuid(), LicenseId = product.LicenseId, ProductId = product.Id, Axis1Value = axis1Value,
        Barcode = Guid.NewGuid().ToString("N")[..12], IsActive = active, CreatedAt = T0, UpdatedAt = T0,
    };

    private static ProductPhoto NewPhoto(Product product, string key, int sortOrder) => new()
    {
        Id = Guid.NewGuid(), LicenseId = product.LicenseId, ProductId = product.Id, ObjectKey = key,
        ContentType = "image/jpeg", SizeBytes = 1024, SortOrder = sortOrder, CreatedAt = T0,
    };

    /// <summary>Verilen bölümlerle eleman açar (lisansın kutucukları açık) ve güncel panel başlığıyla giriş yapar.</summary>
    private static async Task<HttpClient> OperatorClientAsync(ApiFactory factory, Guid licenseId, PanelSection sections)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var girisDegeri = $"pw-{Guid.NewGuid():N}";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            db.OperatorUsers.Add(new OperatorUser
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, Email = email, Name = Guid.NewGuid().ToString("N"),
                PasswordHash = hasher.Hash(girisDegeri), Role = OperatorRoles.Staff, SectionMask = (int)sections,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var client = factory.CreateClient().WithCurrentPanel();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password = girisDegeri });
        var raw = await login.Content.ReadAsStringAsync();
        login.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        var token = JsonSerializer.Deserialize<JsonElement>(raw, Web).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    // ---- yanıt ----

    private static string PathOf(Guid customerId, string? q) =>
        $"/api/panel/customers/{customerId:N}/sale-products"
        + (q is null ? "" : $"?q={Uri.EscapeDataString(q)}");

    private static async Task<(IReadOnlyList<JsonElement> Products, string Raw)> SearchAsync(
        HttpClient client, Guid customerId, string q)
    {
        using var resp = await client.GetAsync(PathOf(customerId, q));
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{q}: {raw}");
        var body = JsonSerializer.Deserialize<JsonElement>(raw, Web);
        body.ValueKind.Should().Be(JsonValueKind.Array, raw);
        return (body.EnumerateArray().ToList(), raw);
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var resp = await client.GetAsync(path);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<JsonElement>(raw, Web);
    }

    private static IEnumerable<string> FieldsOf(JsonElement element)
        => element.EnumerateObject().Select(p => p.Name).ToList();

    private static string? TitleOf(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }
}
