using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.Controllers.Panel;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

public class LicensesWpfCatalogPullControllerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public LicensesWpfCatalogPullControllerTests(ApiFactory factory) => _factory = factory;

    private async Task<(HttpClient Client, Guid LicenseId)> SeedAsync(
        int productCount, bool archiveFirst = false, bool withPhotos = false,
        bool photoOnEvenOnly = false, ApiFactory? overrideFactory = null)
    {
        var f = overrideFactory ?? _factory;
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(f);
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId,
            LicenseKey = "LDK-CATP-" + Guid.NewGuid().ToString("N"),
            SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        };
        db.Licenses.Add(license);

        for (var i = 0; i < productCount; i++)
        {
            var product = new Product
            {
                Id = Guid.NewGuid(), LicenseId = license.Id,
                Code = "A" + (i + 1), Name = "Ürün " + (i + 1),
                DefaultPrice = 100m + i,
                IsArchived = archiveFirst && i == 0,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            };
            db.Products.Add(product);
            db.ProductVariants.Add(new ProductVariant
            {
                Id = Guid.NewGuid(), LicenseId = license.Id, ProductId = product.Id,
                Axis1Value = "M",
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            // withPhotos: tüm ürünlere fotoğraf; photoOnEvenOnly: yalnız çift indeksli
            // ürünlere fotoğraf koyar (tek indeksliler fotoğrafsız kalır). Bu sayede
            // "sayfanın ortasında fotoğrafsız ürün" dalı (continue) kapsanabilir.
            var addPhoto = withPhotos || (photoOnEvenOnly && i % 2 == 0);
            if (addPhoto)
            {
                // Kapak = en KÜÇÜK SortOrder. İki fotoğrafı bilerek ters sırada
                // ekliyoruz ki "ilk eklenen" ile "kapak" karışırsa test yakalasın.
                db.ProductPhotos.Add(new ProductPhoto
                {
                    Id = Guid.NewGuid(), LicenseId = license.Id, ProductId = product.Id,
                    ObjectKey = $"{license.Id:N}/products/{product.Id:N}/ikinci.img",
                    ContentType = "image/jpeg", SizeBytes = 2048, SortOrder = 1,
                    CreatedAt = DateTimeOffset.UtcNow
                });
                db.ProductPhotos.Add(new ProductPhoto
                {
                    Id = Guid.NewGuid(), LicenseId = license.Id, ProductId = product.Id,
                    ObjectKey = $"{license.Id:N}/products/{product.Id:N}/kapak.img",
                    ContentType = "image/jpeg", SizeBytes = 1024, SortOrder = 0,
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
        }

        await db.SaveChangesAsync();
        return (client, license.Id);
    }

    /// <summary>
    /// Tek ürünlü lisans kurar ve ürünün Id'sini de döndürür — SeedAsync yalnız
    /// lisansı veriyor, yayın kodu satırları ise ürüne bağlanmak zorunda.
    /// </summary>
    private async Task<(HttpClient Client, Guid LicenseId, Guid ProductId)>
        NewLicenseWithProductAsync()
    {
        var (client, licenseId) = await SeedAsync(0);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = licenseId,
            Code = "YK1", Name = "Yayın Kodu Ürünü", DefaultPrice = 75m,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();

        return (client, licenseId, product.Id);
    }

    /// <summary>
    /// Yayın kodu satırını doğrudan yazar. <c>CodeNormalized</c> BİLEREK
    /// verilmiyor: türetilmiş kolonu <c>LicenseDbContext.SyncDerivedColumns</c>
    /// dolduruyor, elle yazmak testi üretim kuralından koparırdı.
    /// <paramref name="createdAt"/> parametre: sıralama iddiası ancak zaman
    /// damgaları belirliyse anlamlı.
    /// </summary>
    private async Task AddBroadcastCodeAsync(
        Guid productId, string? sellerAxisValue, string code, DateTimeOffset createdAt)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

        var licenseId = db.Products
            .Where(p => p.Id == productId)
            .Select(p => p.LicenseId)
            .Single();

        db.ProductBroadcastCodes.Add(new ProductBroadcastCode
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = productId,
            SellerAxisValue = sellerAxisValue, Code = code, CreatedAt = createdAt
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Ürün barkodu satırını doğrudan yazar; lisans üründen okunur, numara
    /// <see cref="BarcodeAllocator.Format"/>(<paramref name="n"/>). <c>SellerAxisValueNorm</c>
    /// BİLEREK verilmiyor: türetilmiş kolonu <c>LicenseDbContext.SyncDerivedColumns</c> dolduruyor.
    /// </summary>
    private static async Task AddProductBarcodeAsync(ApiFactory f, Guid productId, string name, string? value, int n)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

        var licenseId = db.Products
            .Where(p => p.Id == productId)
            .Select(p => p.LicenseId)
            .Single();

        db.ProductTargetBarcodes.Add(new ProductTargetBarcode
        {
            LicenseId = licenseId, ProductId = productId, SellerAxisName = name, SellerAxisValue = value,
            Barcode = BarcodeAllocator.Format(n), CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Çekme ucu yayın kodlarını EMEKLİLERİYLE BİRLİKTE gönderir. WPF'in
    /// eşleştiricisi (plan 2/3) eski yayın videolarından gelen kodları da
    /// çözebilmeli — emekli kod hâlâ aynı ürünü gösteriyor.
    /// </summary>
    [Fact]
    public async Task Pull_carries_broadcast_codes_including_retired_ones()
    {
        var (client, licenseId, productId) = await NewLicenseWithProductAsync();

        await AddBroadcastCodeAsync(productId, "Siyah", "ESKI", DateTimeOffset.UtcNow.AddDays(-2));
        await AddBroadcastCodeAsync(productId, "Siyah", "YENI", DateTimeOffset.UtcNow);

        var rows = await client.GetFromJsonAsync<JsonElement>(
            $"/api/v1/licenses/{licenseId}/catalog/products");

        var product = rows.EnumerateArray()
            .First(p => p.GetProperty("id").GetGuid() == productId);
        var codes = product.GetProperty("broadcastCodes");

        codes.GetArrayLength().Should().Be(2);
        codes.EnumerateArray().Select(c => c.GetProperty("code").GetString())
            .Should().BeEquivalentTo(new[] { "YENI", "ESKI" });
        codes[0].GetProperty("code").GetString().Should().Be("YENI",
            "en yeni kod başta gelmeli — güncel olan o");
        codes[0].GetProperty("codeNormalized").GetString().Should().Be("YENI");
    }

    [Fact]
    public async Task Returns_products_with_their_variants()
    {
        var (client, licenseId) = await SeedAsync(1);

        var rows = await client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/v1/licenses/{licenseId}/catalog/products");

        rows!.Should().ContainSingle();
        rows[0].GetProperty("code").GetString().Should().Be("A1");
        rows[0].GetProperty("nameSearch").GetString().Should().Be("ÜRÜN 1".Replace("Ü", "U"));
        rows[0].GetProperty("variants").GetArrayLength().Should().Be(1);
    }

    /// <summary>
    /// Varyant JSON'unda ölü kod alanları (variantCode/axis1Code/axis2Code)
    /// bulunmamalı. Kavram sunucudan 920c40c ile silindi; alanlar bir süre
    /// "geçici uyum kalkanı" olarak telde taşındı. Sürüm arkeolojisi
    /// (2026-09-14) kalkanın hiçbir saha sürümünü korumadığını gösterdi —
    /// alanları okuyan replika şeması (SQLite 025) yalnız 027 ile birlikte,
    /// ilk kez v0.8.0'da çıktı ve o sürümün DTO'sunda alanlar zaten yoktu.
    /// Geri gelirlerse bu test kırılır ve bu hikâyeyi anlatır.
    /// </summary>
    [Fact]
    public async Task Variant_json_does_not_carry_removed_code_fields()
    {
        var (client, licenseId) = await SeedAsync(1);

        var rows = await client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/v1/licenses/{licenseId}/catalog/products");

        var variant = rows![0].GetProperty("variants")[0];
        variant.TryGetProperty("variantCode", out _).Should().BeFalse(
            "uyum kalkanı kaldırıldı — ölü alan tele geri dönmemeli");
        variant.TryGetProperty("axis1Code", out _).Should().BeFalse();
        variant.TryGetProperty("axis2Code", out _).Should().BeFalse();
        // Gerçekten taşınan alanlar yerli yerinde kalmalı:
        variant.TryGetProperty("axis1Value", out _).Should().BeTrue();
        variant.TryGetProperty("barcode", out _).Should().BeTrue();
        variant.TryGetProperty("isActive", out _).Should().BeTrue();
    }

    /// <summary>
    /// Varyant sırası tel sözleşmesinin parçası: WPF geleni yeniden sıralamıyor,
    /// dizi indeksini SortOrder olarak yazıyor. Bu yüzden sıra veritabanının
    /// collation'ına bağlı olamaz. Kural bugün <c>SizeOrder</c>: renk adları onun
    /// "diğer" sınıfına düşer ve orada normalize yazı ORDINAL karşılaştırılır
    /// (test adı bu kuralın SizeOrder'dan önceki hâlinden kalma).
    ///
    /// Kurgu bunu zorluyor: değerler hem büyük/küçük harf hem Türkçe harf farkı
    /// taşıyor ve ekleme sırası bilerek ters. Normalize hâlleri "KIRMIZI",
    /// "SIYAH", "TURUNCU" — ordinal sıra bu. Ham değerde ya da harf duyarsız bir
    /// collation'da "Turuncu" ile "siyah" yer değiştirebilirdi.
    /// </summary>
    [Fact]
    public async Task Variants_are_ordered_ordinally_by_normalized_axis_values()
    {
        var (client, licenseId) = await SeedAsync(0);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = licenseId,
            Code = "VAR1", Name = "Sıralama Ürünü", DefaultPrice = 50m,
            Axis1Name = "Renk",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.Products.Add(product);

        foreach (var deger in new[] { "Turuncu", "siyah", "Kırmızı" })
            db.ProductVariants.Add(new ProductVariant
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = product.Id,
                Axis1Value = deger,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });

        await db.SaveChangesAsync();

        var rows = await client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/v1/licenses/{licenseId}/catalog/products");

        var variants = rows!.Single(r => r.GetProperty("code").GetString() == "VAR1")
                            .GetProperty("variants");

        variants.EnumerateArray()
            .Select(v => v.GetProperty("axis1Value").GetString())
            .Should().Equal("Kırmızı", "siyah", "Turuncu");
    }

    [Fact]
    public async Task Variants_follow_the_size_ladder()
    {
        var (client, licenseId) = await SeedAsync(0);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var now = DateTimeOffset.UtcNow;
            var product = new Product { Id = Guid.NewGuid(), LicenseId = licenseId, Code = "BED1", Name = "Örnek Elbise",
                DefaultPrice = 50m, Axis1Name = "Beden", Axis1Role = AxisRole.Viewer, CreatedAt = now, UpdatedAt = now };
            db.Products.Add(product);
            foreach (var value in new[] { "XL", "10", "M", "4", "S", "L" })
                db.ProductVariants.Add(new ProductVariant { Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = product.Id,
                    Axis1Value = value, Barcode = $"b-{Guid.NewGuid():N}", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }
        var rows = await client.GetFromJsonAsync<List<JsonElement>>($"/api/v1/licenses/{licenseId}/catalog/products");
        rows!.Single(r => r.GetProperty("code").GetString() == "BED1").GetProperty("variants").EnumerateArray()
            .Select(v => v.GetProperty("axis1Value").GetString()).Should().Equal("S", "M", "L", "XL", "4", "10");
    }

    /// <summary>
    /// Eski Renk × Beden kartında bedenler 2. eksende: önce renk, sonra renk içinde beden sırası. Ordinal sıra
    /// Siyah'ın içinde L'yi S'nin önüne koyardı.
    /// </summary>
    [Fact]
    public async Task Variants_follow_the_size_ladder_on_the_second_axis()
    {
        var (client, licenseId) = await SeedAsync(0);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var now = DateTimeOffset.UtcNow;
            var product = new Product { Id = Guid.NewGuid(), LicenseId = licenseId, Code = "BED2", Name = "Örnek Elbise",
                DefaultPrice = 50m, Axis1Name = "Renk", Axis1Role = AxisRole.Seller, Axis2Name = "Beden", Axis2Role = AxisRole.Viewer,
                CreatedAt = now, UpdatedAt = now };
            db.Products.Add(product);
            foreach (var (renk, beden) in new[] { ("Siyah", "L"), ("Kırmızı", "S"), ("Siyah", "S") })
                db.ProductVariants.Add(new ProductVariant { Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = product.Id,
                    Axis1Value = renk, Axis2Value = beden, Barcode = $"b-{Guid.NewGuid():N}", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }
        var rows = await client.GetFromJsonAsync<List<JsonElement>>($"/api/v1/licenses/{licenseId}/catalog/products");
        rows!.Single(r => r.GetProperty("code").GetString() == "BED2").GetProperty("variants").EnumerateArray()
            .Select(v => $"{v.GetProperty("axis1Value").GetString()}/{v.GetProperty("axis2Value").GetString()}")
            .Should().Equal("Kırmızı/S", "Siyah/S", "Siyah/L");
    }

    /// <summary>
    /// Tek ekranla açılan kart masaüstü telinde bugünkü şekliyle gelir (tasarım §2.3 madde 7): alanlar aynı, sahte
    /// satır yok, bedenler küçükten büyüğe, izleyici ekseni 2; bedensiz kartın tek otomatik satırı değersiz.
    /// </summary>
    [Fact]
    public async Task Single_screen_card_keeps_the_desktop_wire_shape()
    {
        var (client, licenseId) = await SeedAsync(0);
        var (sized, plain) = (Guid.NewGuid(), Guid.NewGuid());
        (await client.PostAsJsonAsync("/api/panel/products/complete",
            PanelProductCompleteTests.With(PanelProductCompleteTests.Bedenli(sized, ("XL", null), ("S", 1), ("M", null), ("L", null)), "broadcastCode", "NAR")))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.PostAsJsonAsync("/api/panel/products/complete", PanelProductCompleteTests.Bedensiz(plain, 2))).StatusCode.Should().Be(HttpStatusCode.Created);
        var rows = await client.GetFromJsonAsync<List<JsonElement>>($"/api/v1/licenses/{licenseId}/catalog/products");
        var card = rows!.Single(r => r.GetProperty("id").GetGuid() == sized);
        card.EnumerateObject().Select(p => p.Name).Should().Equal("id", "categoryId", "code", "name", "nameSearch", "defaultPrice", "shelfLocation",
            "axis1Name", "axis1Role", "axis2Name", "axis2Role", "updatedAt", "coverPhotoKey", "coverPhotoUrl", "variants", "broadcastCodes");
        (card.GetProperty("axis1Name").GetString(), card.GetProperty("axis1Role").GetInt32()).Should().Be(("Beden", 2));
        var variants = card.GetProperty("variants").EnumerateArray().ToList();
        variants.Select(v => v.GetProperty("axis1Value").GetString()).Should().Equal("S", "M", "L", "XL");
        variants.Should().OnlyContain(v => v.EnumerateObject().Select(p => p.Name).SequenceEqual(new[] { "id", "axis1Value", "axis2Value", "barcode", "isActive" }));
        card.GetProperty("broadcastCodes").EnumerateArray().Select(c => (c.GetProperty("code").GetString(), c.GetProperty("sellerAxisValue").ValueKind))
            .Should().Equal(("NAR", JsonValueKind.Null));
        rows.Single(r => r.GetProperty("id").GetGuid() == plain).GetProperty("variants").EnumerateArray()
            .Should().ContainSingle().Which.GetProperty("axis1Value").ValueKind.Should().Be(JsonValueKind.Null);
    }

    /// <summary>
    /// Bayrak kapalıyken (varsayılan) ürün barkodu satırı olsa da alan telde yoktur (tasarım §5.5): masaüstü bugünkü
    /// gibi davranır.
    /// </summary>
    [Fact]
    public async Task Product_barcodes_are_absent_while_the_flag_is_off()
    {
        var (client, licenseId, productId) = await NewLicenseWithProductAsync();
        await AddProductBarcodeAsync(_factory, productId, "", null, 1);
        var raw = await client.GetStringAsync($"/api/v1/licenses/{licenseId}/catalog/products");
        // Yokluk gerçek bir kartta ölçülsün: boş liste de "alan yok" derdi.
        JsonSerializer.Deserialize<List<JsonElement>>(raw)!.Should().ContainSingle()
            .Which.GetProperty("id").GetGuid().Should().Be(productId);
        raw.Should().NotContain("productBarcodes");
    }

    /// <summary>
    /// Bayrak açıkken ürün barkodları ürün düzeyinde ve en sonda gelir, <c>variants</c>'a asla girmez: eski masaüstü
    /// oraya giren her satırı gerçek beden sayar (tasarım §5.6). Yalnız canlı satırlar gider (uyuyan ve yetim düşer),
    /// sıra normalize değere göre ordinal; satırsız satıcı eksenli üründe boş dizi. Satırlar sıralı yazılmaz (Mavi
    /// Kırmızı'dan önce), sıra iddiası ekleme sırasıyla geçmesin. Yalnız pasif bedende kalan renk de canlıdır
    /// (etkin ya da pasif, tasarım §5.4): çekme varyantları süzerek verseydi o rengin satırı düşerdi.
    /// </summary>
    [Fact]
    public async Task Product_barcodes_ride_on_the_product_and_never_inside_variants()
    {
        await using var on = new ProductBarcodesApiFactory();
        var (client, licenseId) = await SeedAsync(0, overrideFactory: on);
        // Doğrudan yaz: colored ("RNK1", Renk satıcı + Beden izleyici; Kırmızı/S, Kırmızı/M pasif, Mavi/S), plain ("TEK1", eksensiz, otomatik satır),
        // bare ("BOS1", Renk satıcı, Siyah, satırsız), passive ("PAS1", Renk satıcı; Siyah yalnız pasif, Beyaz etkin). Satırlar: colored
        // (Renk,Mavi,12), (Renk,Kırmızı,11), (Renk,Yeşil,13) yetim, (Model,Kırmızı,14) ve ("",null,15) uyuyan; plain ("",null,16);
        // passive (Renk,Siyah,17), (Renk,Beyaz,18).
        var (colored, plain, bare, passive) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using (var scope = on.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.Products.AddRange(
                new Product { Id = colored, LicenseId = licenseId, Code = "RNK1", Name = "Örnek Renkli Elbise", DefaultPrice = 50m,
                    Axis1Name = "Renk", Axis1Role = AxisRole.Seller, Axis2Name = "Beden", Axis2Role = AxisRole.Viewer,
                    CreatedAt = now, UpdatedAt = now },
                new Product { Id = plain, LicenseId = licenseId, Code = "TEK1", Name = "Örnek Tek Ürün", DefaultPrice = 50m,
                    CreatedAt = now, UpdatedAt = now },
                new Product { Id = bare, LicenseId = licenseId, Code = "BOS1", Name = "Örnek Satırsız Ürün", DefaultPrice = 50m,
                    Axis1Name = "Renk", Axis1Role = AxisRole.Seller, CreatedAt = now, UpdatedAt = now },
                new Product { Id = passive, LicenseId = licenseId, Code = "PAS1", Name = "Örnek Pasif Renkli Ürün", DefaultPrice = 50m,
                    Axis1Name = "Renk", Axis1Role = AxisRole.Seller, CreatedAt = now, UpdatedAt = now });
            foreach (var (productId, axis1, axis2, active) in new (Guid, string?, string?, bool)[]
                     {
                         (colored, "Kırmızı", "S", true), (colored, "Kırmızı", "M", false), (colored, "Mavi", "S", true),
                         (plain, null, null, true), (bare, "Siyah", null, true),
                         (passive, "Siyah", null, false), (passive, "Beyaz", null, true),
                     })
                db.ProductVariants.Add(new ProductVariant { Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = productId,
                    Axis1Value = axis1, Axis2Value = axis2, IsActive = active, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }
        foreach (var (productId, name, value, n) in new (Guid, string, string?, int)[]
                 {
                     (colored, "Renk", "Mavi", 12), (colored, "Renk", "Kırmızı", 11), (colored, "Renk", "Yeşil", 13),
                     (colored, "Model", "Kırmızı", 14), (colored, "", null, 15), (plain, "", null, 16),
                     (passive, "Renk", "Siyah", 17), (passive, "Renk", "Beyaz", 18),
                 })
            await AddProductBarcodeAsync(on, productId, name, value, n);

        var rows = await client.GetFromJsonAsync<List<JsonElement>>($"/api/v1/licenses/{licenseId}/catalog/products");
        JsonElement Card(Guid id) => rows!.Single(r => r.GetProperty("id").GetGuid() == id);
        static (string?, string)[] Of(JsonElement card) => card.GetProperty("productBarcodes").EnumerateArray()
            .Select(b => (b.GetProperty("sellerAxisValue").GetString(), b.GetProperty("barcode").GetString()!)).ToArray();
        Card(colored).EnumerateObject().Select(p => p.Name).Should().Equal("id", "categoryId", "code", "name", "nameSearch", "defaultPrice",
            "shelfLocation", "axis1Name", "axis1Role", "axis2Name", "axis2Role", "updatedAt", "coverPhotoKey", "coverPhotoUrl", "variants",
            "broadcastCodes", "productBarcodes");
        foreach (var id in new[] { colored, plain, bare })
            Card(id).GetProperty("variants").EnumerateArray().Should().OnlyContain(v => v.EnumerateObject().Select(p => p.Name)
                .SequenceEqual(new[] { "id", "axis1Value", "axis2Value", "barcode", "isActive" }));
        Card(colored).GetProperty("variants").GetArrayLength().Should().Be(3);
        Of(Card(colored)).Should().Equal(("Kırmızı", BarcodeAllocator.Format(11)), ("Mavi", BarcodeAllocator.Format(12)));
        Of(Card(plain)).Should().Equal(((string?)null, BarcodeAllocator.Format(16)));
        Of(Card(bare)).Should().BeEmpty();
        Of(Card(passive)).Should().Equal(("Beyaz", BarcodeAllocator.Format(18)), ("Siyah", BarcodeAllocator.Format(17)));
    }

    [Fact]
    public async Task Archived_products_are_excluded()
    {
        var (client, licenseId) = await SeedAsync(2, archiveFirst: true);

        var rows = await client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/v1/licenses/{licenseId}/catalog/products");

        rows!.Should().ContainSingle();
        rows[0].GetProperty("code").GetString().Should().Be("A2");
    }

    [Fact]
    public async Task Pages_through_the_whole_catalog_with_the_after_cursor()
    {
        var (client, licenseId) = await SeedAsync(5);

        var seen = new List<Guid>();
        Guid? after = null;
        while (true)
        {
            var url = $"/api/v1/licenses/{licenseId}/catalog/products?take=2"
                      + (after is null ? "" : $"&after={after}");
            var page = await client.GetFromJsonAsync<List<JsonElement>>(url);
            if (page!.Count == 0) break;
            seen.AddRange(page.Select(p => p.GetProperty("id").GetGuid()));
            after = seen[^1];
        }

        seen.Should().HaveCount(5);
        seen.Should().OnlyHaveUniqueItems();
        seen.Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task Another_customers_license_is_not_readable()
    {
        var (client, _) = await SeedAsync(1);
        var (_, otherLicenseId) = await SeedAsync(1);

        var resp = await client.GetAsync($"/api/v1/licenses/{otherLicenseId}/catalog/products");

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Cover_photo_is_the_smallest_sort_order()
    {
        var (client, licenseId) = await SeedAsync(1, withPhotos: true);

        var rows = await client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/v1/licenses/{licenseId}/catalog/products");

        var key = rows![0].GetProperty("coverPhotoKey").GetString();
        key.Should().EndWith("/kapak.img");

        // URL imzalı ve kısa ömürlü; sözleşme "anahtarı içeren bir adres dönüyor".
        rows[0].GetProperty("coverPhotoUrl").GetString().Should().Contain(key!);
    }

    [Fact]
    public async Task Product_without_photos_reports_null_cover()
    {
        var (client, licenseId) = await SeedAsync(1);

        var rows = await client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/v1/licenses/{licenseId}/catalog/products");

        rows![0].GetProperty("coverPhotoKey").ValueKind.Should().Be(JsonValueKind.Null);
        rows[0].GetProperty("coverPhotoUrl").ValueKind.Should().Be(JsonValueKind.Null);
    }

    /// <summary>
    /// Döngü doğruluğu: her satırın kendi coverPhotoKey/coverPhotoUrl ikilisi
    /// eşleşiyor; fotoğrafsız satırlarda ikisi de null. Tek ürünlü testlerde
    /// rows[i] yerine rows[0] yazılsa geçer — bu test birden çok ürünle
    /// gerçek indekslemeyi zorlar ve "continue" dalını kapsama alır.
    /// </summary>
    [Fact]
    public async Task Each_row_gets_its_own_cover_photo_url_and_photoless_rows_are_null()
    {
        // 4 ürün: 0. ve 2. (çift seed indeksi) fotoğraflı, 1. ve 3. fotoğrafsız.
        // API Id üstünde sıralıyor — seed sırası != API sırası olabilir. Bunun
        // için her satırı coverPhotoKey varlığına göre ayrı ayrı doğruluyoruz:
        // fotoğraflı satırda URL anahtarını içermeli, fotoğrafsızda ikisi de null.
        var (client, licenseId) = await SeedAsync(4, photoOnEvenOnly: true);

        var rows = await client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/v1/licenses/{licenseId}/catalog/products");

        rows!.Should().HaveCount(4);

        // Tam 2 satır fotoğraflı, 2 satır fotoğrafsız olmalı.
        var withKey = rows.Where(r =>
            r.GetProperty("coverPhotoKey").ValueKind == JsonValueKind.String).ToList();
        var withoutKey = rows.Where(r =>
            r.GetProperty("coverPhotoKey").ValueKind == JsonValueKind.Null).ToList();

        withKey.Should().HaveCount(2, because: "çift-indeksli 2 ürün fotoğraflı");
        withoutKey.Should().HaveCount(2, because: "tek-indeksli 2 ürün fotoğrafsız");

        // Fotoğraflı satırlar: kapak anahtarı ve imzalı URL dolu, birbirine uygun.
        foreach (var row in withKey)
        {
            var key = row.GetProperty("coverPhotoKey").GetString()!;
            key.Should().EndWith("/kapak.img", because: "kapak en küçük SortOrder olmalı");
            var url = row.GetProperty("coverPhotoUrl");
            url.ValueKind.Should().Be(JsonValueKind.String, because: "imzalı URL almalı");
            url.GetString().Should().Contain(key, because: "URL kendi anahtarını içermeli");
        }

        // Fotoğrafsız satırlar: her ikisi de null.
        foreach (var row in withoutKey)
        {
            row.GetProperty("coverPhotoUrl").ValueKind.Should().Be(JsonValueKind.Null,
                because: "fotoğrafsız satırda coverPhotoUrl null olmalı");
        }
    }

    /// <summary>
    /// Hata dayanıklılığı: imzalama fırlattığında sayfa yine 200 döner,
    /// coverPhotoKey dolu ama coverPhotoUrl null kalır — katalog kurulabilir.
    /// </summary>
    [Fact]
    public async Task Signing_failure_keeps_page_200_and_sets_cover_url_to_null()
    {
        using var factory = new ThrowingStorageApiFactory();
        var (client, licenseId) = await SeedAsync(1, withPhotos: true, overrideFactory: factory);

        var rows = await client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/v1/licenses/{licenseId}/catalog/products");

        rows!.Should().ContainSingle();
        rows[0].GetProperty("coverPhotoKey").GetString().Should().EndWith("/kapak.img");
        rows[0].GetProperty("coverPhotoUrl").ValueKind.Should().Be(JsonValueKind.Null);
    }

    /// <summary>
    /// CreateDownloadUrlAsync her çağrıda fırlatan storage. İmzalama hata
    /// dayanıklılığı testinde kullanılır.
    /// </summary>
    private sealed class ThrowingStorageApiFactory : ApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<OrderDeck.LicenseServer.Services.BroadcastPosts.IBroadcastMediaStorage>();
                services.AddSingleton<OrderDeck.LicenseServer.Services.BroadcastPosts.IBroadcastMediaStorage>(
                    new ThrowingBroadcastMediaStorage());
            });
        }
    }

    private sealed class ThrowingBroadcastMediaStorage :
        OrderDeck.LicenseServer.Services.BroadcastPosts.IBroadcastMediaStorage
    {
        public Task<string> CreateUploadUrlAsync(string objectKey, string contentType,
            long sizeBytes, CancellationToken ct = default)
            => Task.FromResult($"https://stub.local/{objectKey}?upload=1");

        public Task<string> CreateDownloadUrlAsync(string objectKey, CancellationToken ct = default)
            => throw new InvalidOperationException("Test: R2 kimlik bilgisi eksik — imzalama başarısız.");

        public Task<OrderDeck.LicenseServer.Services.BroadcastPosts.MediaObjectInfo?> HeadAsync(
            string objectKey, CancellationToken ct = default)
            => Task.FromResult<OrderDeck.LicenseServer.Services.BroadcastPosts.MediaObjectInfo?>(null);

        public Task<IReadOnlyList<OrderDeck.LicenseServer.Services.BroadcastPosts.MediaObjectListing>> ListAsync(
            string prefix, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<OrderDeck.LicenseServer.Services.BroadcastPosts.MediaObjectListing>>(
                Array.Empty<OrderDeck.LicenseServer.Services.BroadcastPosts.MediaObjectListing>());

        public Task DeleteAsync(string objectKey, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<OrderDeck.LicenseServer.Services.BroadcastPosts.MediaDeleteFailure>> DeleteObjectsAsync(
            IReadOnlyList<string> keys, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<OrderDeck.LicenseServer.Services.BroadcastPosts.MediaDeleteFailure>>(
                Array.Empty<OrderDeck.LicenseServer.Services.BroadcastPosts.MediaDeleteFailure>());
    }

    [Fact]
    public async Task Categories_are_returned_ordered_by_path()
    {
        // Düzeltme 2: çocuğu önce AddRange'e koyuyor, adlar ters alfabetik seçildi.
        //   - Ekleme sırası yanlış cevabı verirdi (alt → kok).
        //   - Ad sıralaması da yanlış cevabı verirdi ("Ayakkabı" < "Üst Giyim" → alt önce).
        // Yalnız Path sıralaması doğru ata-önce sırayı üretebilir.
        //
        // Düzeltme 3: pasif (IsActive=false) üçüncü kategori eklendi ve döndüğü
        // doğrulandı; inceleyen'in .Where(c => c.IsActive) eklemesine karşı dayanıklı.
        // Ayrı test yerine burada tutuldu: kurgu zaten üç-kategori senaryosuna hazır
        // ve pasif sözleşme sıralama sözleşmesiyle aynı uçla korunuyor.
        var (client, licenseId) = await SeedAsync(0);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

        var kok = new Category
        {
            Id = Guid.NewGuid(), LicenseId = licenseId,
            // "Üst Giyim" alfabetik olarak "Ayakkabı"dan SONRA gelir;
            // ad sıralaması kok'u sona iterdi — Path sıralaması önce koyuyor.
            Name = "Üst Giyim",
            SortOrder = 0, IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        kok.Path = $"/{kok.Id:N}/";

        // Uç yalnız "ata önce, çocuk sonra" garantisi veriyor; kardeş sırası
        // Path içindeki kendi Id'ye göre lexicografik belirleniyor ve bu Id
        // Guid.NewGuid() olduğundan rastgele gelir. Testi deterministik kılmak
        // için iki GUID üretip küçük olanı "Ayakkabı"ya, büyük olanı "Atkı"ya
        // atıyoruz; böylece Ayakkabı < Atkı sırası Path üstünde garantileniyor.
        var childId1 = Guid.NewGuid();
        var childId2 = Guid.NewGuid();
        var (ayakkabiId, atkiId) = string.Compare(
            childId1.ToString("N"), childId2.ToString("N"),
            StringComparison.Ordinal) < 0
            ? (childId1, childId2)
            : (childId2, childId1);

        var alt = new Category
        {
            Id = ayakkabiId, LicenseId = licenseId,
            // "Ayakkabı" alfabetik olarak "Üst Giyim"den ÖNCE gelir;
            // ad sıralaması alt'ı başa iterdi — Path sıralaması çocuğu sonra koyuyor.
            Name = "Ayakkabı",
            ParentCategoryId = kok.Id, SortOrder = 0, IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        alt.Path = $"/{kok.Id:N}/{alt.Id:N}/";

        // Düzeltme 3: pasif kategori — kökün ikinci çocuğu. "Atkı" alfabetik olarak
        // "Ayakkabı"dan ÖNCE gelir; ad sıralaması onu alt'ın da önüne koyardı.
        // Path sıralaması doğru sırayı (kok → alt → pasif) koruyor.
        var pasif = new Category
        {
            Id = atkiId, LicenseId = licenseId,
            Name = "Atkı",
            ParentCategoryId = kok.Id, SortOrder = 1, IsActive = false,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        pasif.Path = $"/{kok.Id:N}/{pasif.Id:N}/";

        // Çocukları önce ekliyoruz — ekleme sırası yanlış cevabı verirdi.
        db.Categories.AddRange(alt, pasif, kok);
        await db.SaveChangesAsync();

        var rows = await client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/v1/licenses/{licenseId}/catalog/categories");

        // Pasif kategori de dönmeli (Düzeltme 3).
        rows!.Should().HaveCount(3);
        // Path sıralaması: kok → alt → pasif (Düzeltme 2).
        rows[0].GetProperty("name").GetString().Should().Be("Üst Giyim");
        rows[1].GetProperty("name").GetString().Should().Be("Ayakkabı");
        rows[1].GetProperty("parentCategoryId").GetString()
               .Should().Be(kok.Id.ToString());
        rows[2].GetProperty("name").GetString().Should().Be("Atkı");
        rows[2].GetProperty("parentCategoryId").GetString()
               .Should().Be(kok.Id.ToString());
    }

    [Fact]
    public async Task Categories_of_a_foreign_license_are_not_returned()
    {
        // Düzeltme 1: rastgele Guid yerine gerçek yabancı lisans tohumlanıyor.
        // Önceki sürüm yalnız "var olmayan lisans 404 döner" diyordu.
        // Bu sürüm iki ayrı müşteri oluşturur; birincinin istemcisi ikincinin
        // lisansını isteyerek kiracı yalıtımını zorlar.
        var (client, _) = await SeedAsync(0);
        var (_, yabanciLicenseId) = await SeedAsync(0);

        var res = await client.GetAsync(
            $"/api/v1/licenses/{yabanciLicenseId}/catalog/categories");

        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
