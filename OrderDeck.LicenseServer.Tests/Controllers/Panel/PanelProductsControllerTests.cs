using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using OrderDeck.Shared.Text;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

public class PanelProductsControllerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public PanelProductsControllerTests(ApiFactory f) => _factory = f;

    private sealed record VariantDto(
        Guid Id, string? Axis1Value, string? Axis2Value,
        string? Barcode, bool IsActive);

    private sealed record PhotoRow(
        Guid Id, string ObjectKey, string ContentType, long SizeBytes,
        int? Width, int? Height, int SortOrder, string Url);

    private sealed record ProductDto(
        Guid Id, Guid? CategoryId, string Code, string Name,
        decimal DefaultPrice, decimal? Cost,
        string? ShelfLocation,
        string? Axis1Name, int? Axis1Role,
        string? Axis2Name, int? Axis2Role,
        List<PhotoRow> Photos,
        bool IsArchived, List<VariantDto> Variants);

    private sealed record ProductRow(
        Guid Id, Guid? CategoryId, string Code, string Name,
        decimal DefaultPrice, bool IsArchived, string? CoverUrl, int VariantCount,
        bool? HasBroadcastCode);

    private sealed record ProductPage(List<ProductRow> Items, int Total);

    private sealed record CategoryDto(
        Guid Id, Guid? ParentCategoryId, string Name, string Path,
        int Depth, int SortOrder, bool IsActive);

    private static async Task<string?> TitleAsync(HttpResponseMessage resp)
    {
        var json = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
    }

    private static async Task<string?> DetailAsync(HttpResponseMessage resp)
    {
        var json = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("detail", out var d) ? d.GetString() : null;
    }

    /// <summary>Durum, <c>title</c> ve <c>detail</c> birebir.</summary>
    private static async Task ExpectAsync(HttpResponseMessage resp, int status, string title, string detail)
        => ((int)resp.StatusCode, await TitleAsync(resp), await DetailAsync(resp)).Should().Be((status, title, detail));

    /// <summary>
    /// <c>[MaxLength]</c> ihlalini [ApiController] standart
    /// <c>ValidationProblemDetails</c> ile döner — <c>Problem(title: "…")</c>
    /// slug'ıyla değil. Bu yüzden başlık yerine <c>errors</c> sözlüğüne bakılır.
    /// </summary>
    private static async Task<bool> HasValidationErrorAsync(
        HttpResponseMessage resp, string field)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(
            await resp.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("errors", out var errors)
               && errors.TryGetProperty(field, out _);
    }

    private Task<(HttpClient client, Guid licenseId)> SeedAsync() => SeedAsync(_factory);

    private static async Task<(HttpClient client, Guid licenseId)> SeedAsync(ApiFactory factory)
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId,
            LicenseKey = "LDK-PROD-" + Guid.NewGuid().ToString("N"),
            SkuCode = "STD", ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return (client, license.Id);
    }

    private static async Task<CategoryDto> CreateCategoryAsync(
        HttpClient client, string name, Guid? parentId = null)
    {
        var resp = await client.PostAsJsonAsync("/api/panel/categories",
            new { name, parentCategoryId = parentId, sortOrder = 0 });
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await resp.Content.ReadFromJsonAsync<CategoryDto>())!;
    }

    private static Task<HttpResponseMessage> PostProductAsync(
        HttpClient client, string name, Guid? categoryId = null,
        decimal price = 100m, decimal? cost = null,
        string? axis1Name = null, int? axis1Role = null,
        string? axis2Name = null, int? axis2Role = null)
        => client.PostAsJsonAsync("/api/panel/products", new
        {
            name, categoryId, defaultPrice = price, cost,
            axis1Name, axis1Role, axis2Name, axis2Role,
        });

    private static async Task<ProductDto> CreateProductAsync(
        HttpClient client, string name, Guid? categoryId = null,
        decimal price = 100m, string? axis1Name = null, int? axis1Role = null,
        string? axis2Name = null, int? axis2Role = null)
    {
        var resp = await PostProductAsync(client, name, categoryId, price,
            null, axis1Name, axis1Role, axis2Name, axis2Role);
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
    }

    private static Task<HttpResponseMessage> PutProductAsync(
        HttpClient client, ProductDto product,
        string? axis1Name = null, int? axis1Role = null,
        string? axis2Name = null, int? axis2Role = null)
        => client.PutAsJsonAsync($"/api/panel/products/{product.Id}", new
        {
            name = product.Name,
            categoryId = product.CategoryId,
            defaultPrice = product.DefaultPrice,
            cost = product.Cost,
            axis1Name, axis1Role, axis2Name, axis2Role,
        });

    private static async Task<VariantDto> PostVariantAsync(
        HttpClient client, Guid productId,
        string? axis1Value = null, string? axis2Value = null)
    {
        var resp = await client.PostAsJsonAsync(
            $"/api/panel/products/{productId}/variants",
            new { axis1Value, axis2Value, isActive = true });
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await resp.Content.ReadFromJsonAsync<VariantDto>())!;
    }

    /// <summary>
    /// Değişmez kural: bir üründeki HER varyantın normalleştirilmiş eksen çifti
    /// tekil olmalı — hangi uç noktanın yazdığı fark etmez. Kolonlar
    /// <c>SaveChanges</c> zincirinde doldurulduğu için yeni bir yazma yolu
    /// normalleştirmeyi atlarsa bu doğrulama düşer.
    /// </summary>
    private void AssertVariantAxesAreUnique(Guid productId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var product = db.Products.Include(p => p.Variants).Single(p => p.Id == productId);

        foreach (var variant in product.Variants)
        {
            variant.Axis1ValueNorm.Should().Be(
                SearchNormalizer.Normalize(variant.Axis1Value),
                "'{0}' varyantının 1. eksen normali kaydedilen değerden türetilmeli",
                variant.Id);
            variant.Axis2ValueNorm.Should().Be(
                SearchNormalizer.Normalize(variant.Axis2Value),
                "'{0}' varyantının 2. eksen normali kaydedilen değerden türetilmeli",
                variant.Id);
        }

        product.Variants
            .Select(v => (v.Axis1ValueNorm, v.Axis2ValueNorm))
            .Should().OnlyHaveUniqueItems("aynı eksen çifti üründe iki kez olamaz");
    }

    [Fact]
    public async Task Requires_authentication()
    {
        var client = _factory.CreateClient();

        var resp = await client.GetAsync("/api/panel/products");

        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Create_assigns_SK00001_to_the_first_product()
    {
        var (client, _) = await SeedAsync();

        var product = await CreateProductAsync(client, "Basic tişört");

        product.Code.Should().Be("SK00001");
    }

    [Fact]
    public async Task Create_assigns_SK00002_to_the_second_product()
    {
        var (client, _) = await SeedAsync();
        await CreateProductAsync(client, "Birinci");

        var second = await CreateProductAsync(client, "İkinci");

        second.Code.Should().Be("SK00002");
        second.Variants.Single().Barcode.Should().Be(BarcodeAllocator.Format(3));
    }

    [Fact]
    public async Task OtomatikBarkod_ElleAlinmisNumarayiYalnizKendiLisansindaAtlar()
    {
        var (client, _) = await SeedAsync();
        var (other, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Renkli", axis1Name: "Renk", axis1Role: 1);
        var manual = await client.PostAsJsonAsync($"/api/panel/products/{product.Id}/variants",
            new { axis1Value = "Mavi", isActive = true, barcode = "0000000001" });
        manual.StatusCode.Should().Be(HttpStatusCode.Created);

        var next = await CreateProductAsync(client, "Tek kalem");
        var first = await CreateProductAsync(other, "Diğer lisans");

        next.Variants.Single().Barcode.Should().Be(BarcodeAllocator.Format(3));
        first.Variants.Single().Barcode.Should().Be("0000000001");
    }

    // Yalnız HTTP hata eşlemesini sınıyoruz. Gerçek iki yazıcı AutoBarcodeRelationalTests'te.
    [Theory]
    [InlineData("urun")]
    [InlineData("eksen")]
    [InlineData("tekli")]
    [InlineData("toplu")]
    public async Task IlkSayacCakismasi_OtomatikNumarayiElleGirilmisGibiGostermez(string path)
    {
        await using var factory = new CounterFaultFactory();
        var (client, _) = await SeedAsync(factory);
        var other = await CreateProductAsync(client, "Diğer", axis1Name: "Renk", axis1Role: 1);
        var target = await CreateProductAsync(client, "Hedef", axis1Name: "Renk", axis1Role: 1);
        factory.Fault.BeforeFailure = async () => await PostVariantAsync(client, other.Id, "Mavi");
        var item = new { axis1Value = "Siyah", isActive = true };
        var variants = $"/api/panel/products/{target.Id}/variants";

        var response = await (path switch
        {
            "urun" => PostProductAsync(client, "Yeni"),
            "eksen" => PutProductAsync(client, target),
            "tekli" => client.PostAsJsonAsync(variants, item),
            "toplu" => client.PostAsJsonAsync($"{variants}/bulk", new { items = new[] { item } }),
            _ => throw new ArgumentOutOfRangeException(nameof(path)),
        });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(response)).Should().Be("barcode-counter-busy");
    }

    [Fact]
    public async Task SayacKaydindakiIlgisizHata_CakismaOlarakYutulmaz()
    {
        await using var factory = new CounterFaultFactory();
        var (client, _) = await SeedAsync(factory);
        var target = await CreateProductAsync(client, "Renkli", axis1Name: "Renk", axis1Role: 1);
        factory.Fault.BeforeFailure = () => Task.CompletedTask;
        factory.Fault.SqlNumber = 547;

        await Assert.ThrowsAsync<DbUpdateException>(() => PostVariantAsync(client, target.Id, "Siyah"));
    }

    [Theory]
    [InlineData(ProductTargetBarcode.BarcodeIndex)]
    [InlineData(ProductTargetBarcode.TargetIndex)]
    public async Task UrunBarkoduIndeksIhlali_SayacMesgul(string index)
    {
        await using var factory = new CounterFaultFactory();
        var (client, _) = await SeedAsync(factory);
        factory.Fault.Index = index;
        factory.Fault.BeforeFailure = () => Task.CompletedTask;
        var resp = await PostProductAsync(client, "Örnek Şal");
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("barcode-counter-busy");
    }

    // İzleyici eksenli kart otomatik satır almaz, yalnız '' hedefinin numarasını alır:
    // kayıttaki sayaç yakalaması otomatik satır olmadan da 409 dönmeli (tasarım §5.3 Yarışlar).
    [Theory]
    [InlineData("PK_BarcodeCounters")]
    [InlineData(ProductTargetBarcode.BarcodeIndex)]
    [InlineData(ProductTargetBarcode.TargetIndex)]
    public async Task IzleyiciEksenliKart_YalnizHedefNumarasiAlirken_SayacMesgul(string index)
    {
        await using var factory = new CounterFaultFactory();
        var (client, _) = await SeedAsync(factory);
        factory.Fault.Index = index;
        factory.Fault.BeforeFailure = () => Task.CompletedTask;
        var resp = await PostProductAsync(client, "Örnek Elbise", axis1Name: "Beden", axis1Role: 2);
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("barcode-counter-busy");
    }

    // Elle yazılan 10 haneli beden barkodu, hedefi zaten olan renkte: istek numara ayırmaz, sayaca tek yazımı dokunuştur
    // (tasarım §5.13). Dokunuş silinirse kayıt sayaçsız geçer (201/200); yakalama otomatik yola daralırsa hata 500 olur.
    [Theory]
    [InlineData("tekli")]
    [InlineData("toplu")]
    public async Task ElleOnHaneliBarkod_YalnizSayacDokunusu_SayacCakismasi_SayacMesgul(string path)
    {
        await using var factory = new CounterFaultFactory();
        var (client, licenseId) = await SeedAsync(factory);
        var card = await CreateProductAsync(client, "Örnek Elbise",
            axis1Name: "Renk", axis1Role: 1, axis2Name: "Beden", axis2Role: 2);
        await PostVariantAsync(client, card.Id, "Siyah", "S");                              // beden 1, Siyah hedefi 2
        var item = new { axis1Value = "Siyah", axis2Value = "M", isActive = true, barcode = BarcodeAllocator.Format(9) };
        var variants = $"/api/panel/products/{card.Id}/variants";
        Task<HttpResponseMessage> SendAsync() => path == "tekli"
            ? client.PostAsJsonAsync(variants, item)
            : client.PostAsJsonAsync($"{variants}/bulk", new { items = new[] { item } });

        factory.Fault.BeforeFailure = () => Task.CompletedTask;
        var resp = await SendAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("barcode-counter-busy");

        // Hata tek seferlik: tekrar yazılır, sıradaki numara yerinde kalır (istek numara ayırmadı).
        (await SendAsync()).StatusCode.Should().Be(path == "tekli" ? HttpStatusCode.Created : HttpStatusCode.OK);
        using var scope = factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().BarcodeCounters
            .SingleAsync(c => c.LicenseId == licenseId)).Next.Should().Be(3);
    }

    // Yeni rengin hedef satırı yazılırken ürün barkodu tablosunun tekil indeksi çakışır (aynı numara ya da aynı hedef
    // eşzamanlı bir yazıcıda kaydedildi): varyant uçları da tekrar dene der (tasarım §5.3 Yarışlar).
    [Theory]
    [InlineData("tekli", ProductTargetBarcode.BarcodeIndex)]
    [InlineData("tekli", ProductTargetBarcode.TargetIndex)]
    [InlineData("toplu", ProductTargetBarcode.BarcodeIndex)]
    [InlineData("toplu", ProductTargetBarcode.TargetIndex)]
    public async Task VaryantEkleme_UrunBarkoduIndeksIhlali_SayacMesgul(string path, string index)
    {
        await using var factory = new CounterFaultFactory();
        var (client, _) = await SeedAsync(factory);
        var card = await CreateProductAsync(client, "Örnek Etek", axis1Name: "Renk", axis1Role: 1);
        factory.Fault.Index = index;
        factory.Fault.BeforeFailure = () => Task.CompletedTask;
        var item = new { axis1Value = "Siyah", isActive = true };                           // beden ve Siyah hedefi numara alır
        var variants = $"/api/panel/products/{card.Id}/variants";
        var resp = await (path == "tekli"
            ? client.PostAsJsonAsync(variants, item)
            : client.PostAsJsonAsync($"{variants}/bulk", new { items = new[] { item } }));
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("barcode-counter-busy");
    }

    // Elle yazılan beden barkodu 10 haneli değil (tedarikçi EAN'ı gibi), renk yeni: beden numara almaz, dokunuş da yok;
    // sayaca yalnız yeni rengin hedef numarası yüzünden yazılır. Yakalama otomatik bedene ya da dokunuşa daralırsa
    // (tekli `automatic || touched`, toplu `autoCount > 0 || touched`) bu kayıttaki sayaç çakışması 500 olur.
    [Theory]
    [InlineData("tekli", "PK_BarcodeCounters")]
    [InlineData("tekli", ProductTargetBarcode.BarcodeIndex)]
    [InlineData("tekli", ProductTargetBarcode.TargetIndex)]
    [InlineData("toplu", "PK_BarcodeCounters")]
    [InlineData("toplu", ProductTargetBarcode.BarcodeIndex)]
    [InlineData("toplu", ProductTargetBarcode.TargetIndex)]
    public async Task VaryantEkleme_ElleOnHaneliOlmayanBarkod_YalnizHedefNumarasi_SayacMesgul(string path, string index)
    {
        await using var factory = new CounterFaultFactory();
        var (client, licenseId) = await SeedAsync(factory);
        var card = await CreateProductAsync(client, "Örnek Etek", axis1Name: "Renk", axis1Role: 1);
        var typed = $"EL-{Guid.NewGuid():N}"[..14];
        var item = new { axis1Value = "Siyah", isActive = true, barcode = typed };          // yalnız Siyah hedefi numara alır
        var variants = $"/api/panel/products/{card.Id}/variants";
        Task<HttpResponseMessage> SendAsync() => path == "tekli"
            ? client.PostAsJsonAsync(variants, item)
            : client.PostAsJsonAsync($"{variants}/bulk", new { items = new[] { item } });

        factory.Fault.Index = index;
        factory.Fault.BeforeFailure = () => Task.CompletedTask;
        var resp = await SendAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("barcode-counter-busy");

        // Hata tek seferlik: tekrar yazılır; beden elle değeri taşır, istek tek numara (hedefin) ayırdı.
        (await SendAsync()).StatusCode.Should().Be(path == "tekli" ? HttpStatusCode.Created : HttpStatusCode.OK);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.ProductVariants.SingleAsync(v => v.ProductId == card.Id)).Barcode.Should().Be(typed);
        (await db.ProductTargetBarcodes.SingleAsync(t => t.ProductId == card.Id)).Barcode.Should().Be(BarcodeAllocator.Format(1));
        (await db.BarcodeCounters.SingleAsync(c => c.LicenseId == licenseId)).Next.Should().Be(2);
    }

    [Theory]
    [InlineData("elle")]
    [InlineData("ad")]
    public async Task VaryantGuncelleme_SayacCakismasi_SayacMesgul(string path)
    {
        await using var factory = new CounterFaultFactory();
        var (client, _) = await SeedAsync(factory);
        var card = await CreateProductAsync(client, "Örnek Elbise", axis1Name: "Renk", axis1Role: 1, axis2Name: "Beden", axis2Role: 2);
        var made = await client.PostAsJsonAsync($"/api/panel/products/{card.Id}/variants/bulk", new { items = new[]
            { new { axis1Value = "Siyah", axis2Value = "S", isActive = true }, new { axis1Value = "Siyah", axis2Value = "M", isActive = true } } });
        var small = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("variants")[0];
        factory.Fault.BeforeFailure = () => Task.CompletedTask;
        var resp = await client.PutAsJsonAsync($"/api/panel/products/{card.Id}/variants/{small.GetProperty("id").GetGuid()}", path == "elle"
            ? new { axis1Value = "Siyah", axis2Value = "S", isActive = true, barcode = (string?)BarcodeAllocator.Format(9) }
            : new { axis1Value = "Beyaz", axis2Value = "S", isActive = true, barcode = small.GetProperty("barcode").GetString() });
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("barcode-counter-busy");
    }

    // Güncellemede ad değişimi yeni rengin hedef satırını yazarken ürün barkodu tablosunun tekil indeksi çakışır (RCSI'de
    // sayaç okunduktan sonra eşzamanlı bir ayırma aynı numarayı kaydetti): ekleme uçları gibi tekrar dene der. Yakalama
    // yalnız sayaca daralırsa bu çakışma 500 olur.
    [Theory]
    [InlineData(ProductTargetBarcode.BarcodeIndex)]
    [InlineData(ProductTargetBarcode.TargetIndex)]
    public async Task VaryantGuncelleme_AdDegisimi_UrunBarkoduIndeksIhlali_SayacMesgul(string index)
    {
        await using var factory = new CounterFaultFactory();
        var (client, _) = await SeedAsync(factory);
        var card = await CreateProductAsync(client, "Örnek Elbise", axis1Name: "Renk", axis1Role: 1, axis2Name: "Beden", axis2Role: 2);
        var made = await client.PostAsJsonAsync($"/api/panel/products/{card.Id}/variants/bulk", new { items = new[]
            { new { axis1Value = "Siyah", axis2Value = "S", isActive = true }, new { axis1Value = "Siyah", axis2Value = "M", isActive = true } } });
        var small = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("variants")[0];
        factory.Fault.Index = index;
        factory.Fault.BeforeFailure = () => Task.CompletedTask;
        var resp = await client.PutAsJsonAsync($"/api/panel/products/{card.Id}/variants/{small.GetProperty("id").GetGuid()}",
            new { axis1Value = "Beyaz", axis2Value = "S", isActive = true, barcode = small.GetProperty("barcode").GetString() });   // Siyah M'de: Beyaz numara alır
        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("barcode-counter-busy");
    }

    [Fact]
    public async Task UrunBarkodu_BayrakKapaliyken_YanittaYok_SatirYineYazilir()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Örnek Şal");
        (await client.GetStringAsync($"/api/panel/products/{product.Id}")).Should().NotContain("productBarcodes");
        using var scope = _factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().ProductTargetBarcodes.SingleAsync(t => t.ProductId == product.Id))
            .Barcode.Should().Be(BarcodeAllocator.Format(2));

        // Kayıt yanıtı da alanı taşımaz: yukarıdaki türlü okuma bilinmeyen alanı sessizce düşürür, ham gövdeye bakılır.
        using var created = await PostProductAsync(client, "Örnek Etek");
        var raw = await created.Content.ReadAsStringAsync();
        created.StatusCode.Should().Be(HttpStatusCode.Created, raw);
        raw.Should().NotContain("productBarcodes");
    }

    private sealed class CounterFaultFactory : ApiFactory
    {
        public CounterFault Fault { get; } = new();
        protected override void ConfigureDbContextOptions(DbContextOptionsBuilder opt) => opt.AddInterceptors(Fault);
    }

    private sealed class CounterFault : SaveChangesInterceptor
    {
        public Func<Task>? BeforeFailure;
        public int SqlNumber = 2627;
        public string Index = "PK_BarcodeCounters";

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (BeforeFailure is not { } before || eventData.Context is not LicenseDbContext db)
                return result;
            var counter = db.ChangeTracker.Entries<BarcodeCounter>().SingleOrDefault();
            if (counter is null) return result;

            BeforeFailure = null;
            await before();
            throw new DbUpdateException("Sayaç yazılamadı",
                SqlExceptionFactory.Create(SqlNumber, $"Kayıt hatası '{Index}'"), [counter]);
        }
    }

    /// <summary>
    /// Sistem kodları SK00001 biçiminde; isim araması NameSearch kolonuna dayanıyor.
    /// Kod araması SK00001 gibi tam kodla çalışır — sistem kodu Türkçe harf içermez.
    /// </summary>
    [Fact]
    public async Task List_finds_a_product_by_its_system_code()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Elbise");
        // Sistem ilk ürüne SK00001 verir.
        product.Code.Should().Be("SK00001");

        var page = await client.GetFromJsonAsync<ProductPage>(
            "/api/panel/products?q=SK00001&page=1&pageSize=20");

        page!.Items.Should().ContainSingle()
            .Which.Code.Should().Be("SK00001");
    }

    /// <summary>
    /// Update sistem koduna dokunmaz; eksen varyantları isim değişiminden
    /// etkilenmez.
    /// </summary>
    [Fact]
    public async Task Update_keeps_the_system_code_unchanged()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Şık Elbise",
            axis1Name: "Renk", axis1Role: 2);
        await PostVariantAsync(client, product.Id, axis1Value: "Siyah");

        var resp = await PutProductAsync(client, product,
            axis1Name: "Renk", axis1Role: 2);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
        dto.Code.Should().Be(product.Code); // SK00001 — değişmez
        AssertVariantAxesAreUnique(product.Id);
    }

    [Fact]
    public async Task Create_400_on_empty_name()
    {
        var (client, _) = await SeedAsync();

        var resp = await PostProductAsync(client, "   ");

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(resp)).Should().Be("missing-name");
    }

    /// <summary>
    /// Kolonlar sınırlı (<c>Name</c> 200, eksen adı 40); sınır DTO'da
    /// duyurulmazsa taşan girdi prod'da kesme hatasına, yani 500'e düşer.
    /// InMemory bunu göremediği için sınır sunucu tarafında kapatılmalı.
    /// Not: <c>Code</c> artık istemciden gelmiyor — o alanın sınırı burada
    /// denetlenmiyor.
    /// </summary>
    [Theory]
    [InlineData("Name")]
    [InlineData("Axis1Name")]
    [InlineData("Axis2Name")]
    public async Task Create_400_when_a_field_exceeds_its_column_limit(string field)
    {
        var (client, _) = await SeedAsync();

        var resp = await PostProductAsync(client,
            name: field == "Name" ? new string('A', CatalogLimits.ProductName + 1) : "Uzun alan",
            axis1Name: field is "Axis1Name" or "Axis2Name"
                ? new string('A', CatalogLimits.AxisName + 1) : null,
            axis1Role: field is "Axis1Name" or "Axis2Name" ? 1 : null,
            axis2Name: field == "Axis2Name"
                ? new string('B', CatalogLimits.AxisName + 1) : null,
            axis2Role: field == "Axis2Name" ? 2 : null);

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await HasValidationErrorAsync(resp, field)).Should().BeTrue();
    }

    [Fact]
    public async Task Update_400_when_the_name_exceeds_its_column_limit()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Kısa ad");

        var resp = await client.PutAsJsonAsync($"/api/panel/products/{product.Id}", new
        {
            name = new string('A', CatalogLimits.ProductName + 1),
            categoryId = (Guid?)null,
            defaultPrice = product.DefaultPrice,
            cost = (decimal?)null,
            axis1Name = (string?)null, axis1Role = (int?)null,
            axis2Name = (string?)null, axis2Role = (int?)null,
        });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await HasValidationErrorAsync(resp, "Name")).Should().BeTrue();
    }

    /// <summary>
    /// <c>page * pageSize</c> int aritmetiğinde taşıyordu: 2147483647 negatif
    /// bir atlamaya dönüşüp <c>OFFSET -N ROWS</c> üretiyor, SQL Server hata
    /// veriyordu. Atlama hiçbir girdide negatif olmamalı.
    /// </summary>
    [Fact]
    public async Task List_does_not_overflow_on_an_absurd_page_number()
    {
        var (client, _) = await SeedAsync();
        await CreateProductAsync(client, "Tek ürün");

        var page = await client.GetFromJsonAsync<ProductPage>(
            $"/api/panel/products?page={int.MaxValue}&pageSize=50");

        page!.Items.Should().BeEmpty();
        page.Total.Should().Be(1);
    }

    [Fact]
    public async Task List_treats_a_negative_page_as_the_first_page()
    {
        var (client, _) = await SeedAsync();
        await CreateProductAsync(client, "Tek ürün");

        var page = await client.GetFromJsonAsync<ProductPage>(
            $"/api/panel/products?page={int.MinValue}&pageSize=50");

        page!.Items.Should().ContainSingle();
    }

    [Fact]
    public async Task Create_400_on_negative_price()
    {
        var (client, _) = await SeedAsync();

        var resp = await PostProductAsync(client, "Eksi fiyat", price: -1m);

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(resp)).Should().Be("invalid-price");
    }

    [Fact]
    public async Task Create_400_on_unknown_category()
    {
        var (client, _) = await SeedAsync();

        var resp = await PostProductAsync(client, "Kayıp kategori", categoryId: Guid.NewGuid());

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(resp)).Should().Be("category-not-found");
    }

    [Fact]
    public async Task EskiOlusturma_BaslikVeMetinlerHarfiHarfine()
    {
        var (client, _) = await SeedAsync();
        await ExpectAsync(await PostProductAsync(client, "  "), 400, "missing-name", "Ürün adı boş olamaz.");
        await ExpectAsync(await PostProductAsync(client, "Örnek Elbise", price: -1m), 400, "invalid-price", "Fiyat ve maliyet negatif olamaz.");
        await ExpectAsync(await PostProductAsync(client, "Örnek Elbise", categoryId: Guid.NewGuid()), 400, "category-not-found", "Kategori bulunamadı.");
        (await CreateProductAsync(client, "Örnek Şal")).Variants.Single().Barcode.Should().Be(BarcodeAllocator.Format(1));
    }

    [Fact]
    public async Task Create_400_when_axis2_is_set_without_axis1()
    {
        var (client, _) = await SeedAsync();

        var resp = await PostProductAsync(client, "Ters eksen",
            axis2Name: "Beden", axis2Role: 1);

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(resp)).Should().Be("axis-order");
    }

    [Fact]
    public async Task Create_400_when_an_axis_has_no_role()
    {
        var (client, _) = await SeedAsync();

        var resp = await PostProductAsync(client, "Rolsüz eksen", axis1Name: "Renk");

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(resp)).Should().Be("missing-axis-role");
    }

    [Fact]
    public async Task Create_400_when_both_axes_share_a_role()
    {
        var (client, _) = await SeedAsync();

        var resp = await PostProductAsync(client, "Çift satıcı",
            axis1Name: "Renk", axis1Role: 1, axis2Name: "Beden", axis2Role: 1);

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(resp)).Should().Be("duplicate-axis-role");
    }

    [Fact]
    public async Task Axisless_product_gets_exactly_one_auto_variant()
    {
        var (client, _) = await SeedAsync();

        var product = await CreateProductAsync(client, "Tek kalem");

        product.Variants.Should().HaveCount(1);
        product.Variants[0].Axis1Value.Should().BeNull();
        product.Variants[0].Axis2Value.Should().BeNull();
        product.Variants[0].Barcode.Should().Be("0000000001");
    }

    [Fact]
    public async Task Product_with_an_axis_starts_with_no_variants()
    {
        var (client, _) = await SeedAsync();

        var product = await CreateProductAsync(client, "Renkli",
            axis1Name: "Renk", axis1Role: 2);

        product.Variants.Should().BeEmpty();
    }

    [Fact]
    public async Task Liste_KodsuzUrunVeArsivDonusu()
    {
        var (client, _) = await SeedAsync();
        var colored = await CreateProductAsync(client, "Renkli ürün", axis1Name: "Renk", axis1Role: 1);
        await PostVariantAsync(client, colored.Id, "Siyah");
        await PostVariantAsync(client, colored.Id, "Beyaz");
        var plain = await CreateProductAsync(client, "Tek seçenekli ürün");

        async Task CheckListAsync(bool plainHasCode)
        {
            var page = await client.GetFromJsonAsync<ProductPage>("/api/panel/products");
            page!.Items.Should().HaveCount(2);
            page.Items.Single(p => p.Id == colored.Id).HasBroadcastCode.Should().BeTrue();
            page.Items.Single(p => p.Id == plain.Id).HasBroadcastCode.Should().Be(plainHasCode);
        }

        (await client.PutAsJsonAsync($"/api/panel/products/{colored.Id}/broadcast-codes",
            new { sellerAxisValue = "Siyah", code = Guid.NewGuid().ToString("N") })).EnsureSuccessStatusCode();
        await CheckListAsync(false);

        var path = $"/api/panel/products/{plain.Id}";
        (await client.PutAsJsonAsync($"{path}/broadcast-codes",
            new { code = Guid.NewGuid().ToString("N") })).EnsureSuccessStatusCode();
        await CheckListAsync(true);

        (await client.PostAsync($"{path}/archive", null)).EnsureSuccessStatusCode();
        (await client.PostAsync($"{path}/unarchive", null)).EnsureSuccessStatusCode();
        await CheckListAsync(false);
    }

    [Fact]
    public async Task Liste_AyniUrunKimligindeBaskaLisansinYayinKodunuSaymaz()
    {
        var (client, _) = await SeedAsync();
        var (_, otherLicenseId) = await SeedAsync();
        var product = await CreateProductAsync(client, "Kodsuz ürün");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        // Yayın kodunun yabancı anahtarı yalnız ProductId, lisans ayrıca süzülmeli.
        db.ProductBroadcastCodes.Add(new ProductBroadcastCode
        {
            ProductId = product.Id, LicenseId = otherLicenseId,
            Code = Guid.NewGuid().ToString("N"), CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var page = await client.GetFromJsonAsync<ProductPage>("/api/panel/products");
        page!.Items.Should().ContainSingle().Which.HasBroadcastCode.Should().BeFalse();
    }

    [Fact]
    public async Task List_filters_by_the_category_subtree()
    {
        var (client, _) = await SeedAsync();
        var erkek = await CreateCategoryAsync(client, "Erkek");
        var tisort = await CreateCategoryAsync(client, "Tişört", erkek.Id);
        var kadin = await CreateCategoryAsync(client, "Kadın");
        await CreateProductAsync(client, "Erkek tişört", categoryId: tisort.Id);
        await CreateProductAsync(client, "Kadın elbise", categoryId: kadin.Id);

        var page = await client.GetFromJsonAsync<ProductPage>(
            $"/api/panel/products?categoryId={erkek.Id}");

        page!.Items.Should().ContainSingle(p => p.Name == "Erkek tişört");
        page.Total.Should().Be(1);
    }

    [Fact]
    public async Task List_filters_by_name_or_code()
    {
        var (client, _) = await SeedAsync();
        await CreateProductAsync(client, "Keten gömlek");
        var pantolon = await CreateProductAsync(client, "Kot pantolon");

        var byName = await client.GetFromJsonAsync<ProductPage>("/api/panel/products?q=pantolon");
        byName!.Items.Should().ContainSingle(p => p.Name == "Kot pantolon");

        var byCode = await client.GetFromJsonAsync<ProductPage>(
            $"/api/panel/products?q={pantolon.Code.ToLowerInvariant()}");
        byCode!.Items.Should().ContainSingle(p => p.Id == pantolon.Id);
    }

    /// <summary>
    /// Alt ağaç filtresi tek bir ilişkilendirilmiş alt sorguya indi (id listesini
    /// istemciye çekip <c>IN (...)</c> göndermek yerine). Kiracı sınırı bu
    /// dönüşümde kaybolmamalı: başka lisansın ürünü hiçbir koşulda sızmamalı.
    /// </summary>
    [Fact]
    public async Task List_never_leaks_another_tenants_products_through_the_subtree_filter()
    {
        var (clientA, _) = await SeedAsync();
        var erkek = await CreateCategoryAsync(clientA, "Erkek");
        var tisort = await CreateCategoryAsync(clientA, "Tişört", erkek.Id);
        var mine = await CreateProductAsync(clientA, "A alt ürünü", categoryId: tisort.Id);

        var (clientB, _) = await SeedAsync();
        var theirs = await CreateProductAsync(
            clientB, "B ürünü",
            categoryId: (await CreateCategoryAsync(clientB, "Erkek")).Id);

        var page = await clientA.GetFromJsonAsync<ProductPage>(
            $"/api/panel/products?categoryId={erkek.Id}");

        page!.Items.Should().ContainSingle(p => p.Id == mine.Id,
            "alt kategorideki ürün üst kategori filtresiyle gelmeli");
        page.Items.Should().NotContain(p => p.Id == theirs.Id);
        page.Total.Should().Be(1);
    }

    /// <summary>
    /// Arama artık veritabanı collation'ına değil, saklanan türetilmiş kolona
    /// dayanıyor: kullanıcının nasıl yazdığı (büyük/küçük harf, Türkçe harf)
    /// sonucu değiştirmemeli. PostgreSQL göçünde bu davranış aynı kalır.
    /// </summary>
    [Theory]
    [InlineData("tisort")]
    [InlineData("TİŞÖRT")]
    [InlineData("kirmizi")]
    [InlineData("  Kırmızı Tişört  ")]
    public async Task List_search_is_case_and_turkish_letter_insensitive(string typed)
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Kırmızı Tişört");

        var page = await client.GetFromJsonAsync<ProductPage>(
            "/api/panel/products?q=" + Uri.EscapeDataString(typed));

        page!.Items.Should().ContainSingle(p => p.Id == product.Id,
            "'{0}' araması ürünü bulmalı", typed);
    }

    [Fact]
    public async Task List_reports_the_variant_count()
    {
        var (client, _) = await SeedAsync();
        await CreateProductAsync(client, "Tek kalem");

        var page = await client.GetFromJsonAsync<ProductPage>("/api/panel/products");

        page!.Items.Single().VariantCount.Should().Be(1);
    }

    [Fact]
    public async Task Get_of_another_tenants_product_returns_404()
    {
        var (clientA, _) = await SeedAsync();
        var product = await CreateProductAsync(clientA, "A ürünü");
        var (clientB, _) = await SeedAsync();

        var resp = await clientB.GetAsync($"/api/panel/products/{product.Id}");

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Kiracı sınırı okumada olduğu gibi YAZMADA da geçerli. Kural 404 (403
    /// değil): başka kiracının kaydı bizim için var olmamalı, varlığını durum
    /// koduyla ele vermek sızıntıdır.
    /// </summary>
    [Fact]
    public async Task Update_404_for_another_tenants_product()
    {
        var (clientA, _) = await SeedAsync();
        var product = await CreateProductAsync(clientA, "A ürünü");
        var (clientB, _) = await SeedAsync();

        var resp = await clientB.PutAsJsonAsync($"/api/panel/products/{product.Id}", new
        {
            name = "B ele geçirdi", categoryId = (Guid?)null,
            defaultPrice = 999m, cost = (decimal?)null,
            axis1Name = (string?)null, axis1Role = (int?)null,
            axis2Name = (string?)null, axis2Role = (int?)null,
        });

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // 404 dönüp yine de yazmış olmak yalnız duruma bakan bir testten kaçar.
        var after = await clientA.GetFromJsonAsync<ProductDto>(
            $"/api/panel/products/{product.Id}");
        after!.Name.Should().Be("A ürünü");
        after.DefaultPrice.Should().Be(100m);
    }

    /// <summary>
    /// Silmede 404 tek başına yetmez: kayıt sahibinin gözünden HÂLÂ DURUYOR
    /// olmalı. 404 dönüp yine de silen bir uç, yalnız durum kodu kontrol eden
    /// bir testin gözünden kaçar.
    /// </summary>
    [Fact]
    public async Task Delete_404_for_another_tenants_product()
    {
        var (clientA, _) = await SeedAsync();
        var product = await CreateProductAsync(clientA, "Silinemeyecek");
        var (clientB, _) = await SeedAsync();

        var resp = await clientB.DeleteAsync($"/api/panel/products/{product.Id}");

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await clientA.GetAsync($"/api/panel/products/{product.Id}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Products.Any(p => p.Id == product.Id).Should().BeTrue();
    }

    [Fact]
    public async Task Update_renames_and_moves_the_product()
    {
        var (client, _) = await SeedAsync();
        var category = await CreateCategoryAsync(client, "Ayakkabı");
        var product = await CreateProductAsync(client, "Eski ad");

        var resp = await client.PutAsJsonAsync($"/api/panel/products/{product.Id}", new
        {
            name = "Yeni ad", categoryId = category.Id,
            defaultPrice = 250m, cost = 120m,
            axis1Name = (string?)null, axis1Role = (int?)null,
            axis2Name = (string?)null, axis2Role = (int?)null,
        });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
        dto.Name.Should().Be("Yeni ad");
        dto.CategoryId.Should().Be(category.Id);
        dto.DefaultPrice.Should().Be(250m);
        dto.Cost.Should().Be(120m);
    }

    /// <summary>
    /// Sahibin yazma sözleşmesi: gövdede olmayan <c>cost</c> maliyete dokunmaz, açık <c>null</c> temizler.
    /// Positional kayıtta ikisi aynı <c>null</c> olarak gelir; ayrım JSON'daki alanın varlığından yapılır.
    /// </summary>
    [Fact]
    public async Task Update_without_the_cost_field_keeps_the_cost_and_explicit_null_clears_it()
    {
        var (client, _) = await SeedAsync();
        var created = await PostProductAsync(client, "Maliyetli", cost: 80m);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var product = (await created.Content.ReadFromJsonAsync<ProductDto>())!;

        var rename = await client.PutAsJsonAsync($"/api/panel/products/{product.Id}",
            new { name = "Yeni ad", defaultPrice = 100m });
        rename.StatusCode.Should().Be(HttpStatusCode.OK);
        (await rename.Content.ReadFromJsonAsync<ProductDto>())!.Cost.Should().Be(80m);

        var clear = await client.PutAsJsonAsync($"/api/panel/products/{product.Id}",
            new { name = "Yeni ad", defaultPrice = 100m, cost = (decimal?)null });
        clear.StatusCode.Should().Be(HttpStatusCode.OK);
        (await clear.Content.ReadFromJsonAsync<ProductDto>())!.Cost.Should().BeNull();
    }

    /// <summary>
    /// Sıradan bir güncelleme (ad/fiyat) sistem koduna dokunmaz.
    /// </summary>
    [Fact]
    public async Task Update_preserves_the_system_code()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Kendi kodu");

        var resp = await PutProductAsync(client, product);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<ProductDto>())!.Code.Should().Be(product.Code);
    }

    /// <summary>
    /// Eksensiz ürün tek otomatik varyant taşır; ürün güncellemesi bu satırı
    /// ne çoğaltır ne siler.
    /// </summary>
    [Fact]
    public async Task Update_keeps_the_single_auto_variant()
    {
        var (client, licenseId) = await SeedAsync();
        var product = await CreateProductAsync(client, "Tek kalem");

        var resp = await client.PutAsJsonAsync($"/api/panel/products/{product.Id}", new
        {
            name = "Yeni ad", categoryId = (Guid?)null,
            defaultPrice = product.DefaultPrice, cost = (decimal?)null,
            axis1Name = (string?)null, axis1Role = (int?)null,
            axis2Name = (string?)null, axis2Role = (int?)null,
        });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
        dto.Code.Should().Be(product.Code); // SK00001 — değişmez
        dto.Variants.Single().Axis1Value.Should().BeNull();
        dto.Variants.Single().Id.Should().Be(product.Variants.Single().Id);
        dto.Variants.Single().Barcode.Should().Be("0000000001");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.BarcodeCounters.Single(c => c.LicenseId == licenseId).Next.Should().Be(3);
    }

    [Fact]
    public async Task Update_keeps_the_axis_variant_untouched()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Renkli",
            axis1Name: "Renk", axis1Role: 2);
        await PostVariantAsync(client, product.Id, axis1Value: "Siyah");

        var resp = await PutProductAsync(client, product,
            axis1Name: "Renk", axis1Role: 2);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
        dto.Code.Should().Be(product.Code); // SK00001 — değişmez
        dto.Variants.Single().Axis1Value.Should().Be("Siyah");
        AssertVariantAxesAreUnique(product.Id);
    }

    [Fact]
    public async Task Update_never_touches_the_barcode()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Barkotlu",
            axis1Name: "Renk", axis1Role: 2);
        var variant = await PostVariantAsync(client, product.Id, axis1Value: "Siyah");

        // Faz 1c'yi taklit et: rafta duran etiket zaten basılmış.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.ProductVariants.Single(v => v.Id == variant.Id).Barcode = "8690000000017";
            await db.SaveChangesAsync();
        }

        var resp = await PutProductAsync(client, product,
            axis1Name: "Renk", axis1Role: 2);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
        dto.Variants.Single().Axis1Value.Should().Be("Siyah");
        dto.Variants.Single().Barcode.Should().Be("8690000000017");
    }

    [Fact]
    public async Task Variant_axes_stay_normalized_across_the_whole_product_lifecycle()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Çok eksenli",
            axis1Name: "Renk", axis1Role: 2, axis2Name: "Beden", axis2Role: 1);
        var code = product.Code; // SK00001 — değişmez

        var siyah = await PostVariantAsync(client, product.Id, "Siyah", "38");
        var beyaz = await PostVariantAsync(client, product.Id, "Beyaz", "40");
        AssertVariantAxesAreUnique(product.Id);

        // 1) Ürün güncellendi (eksenler aynı) — varyantların eksen değerleri korunmalı.
        (await PutProductAsync(client, product,
            axis1Name: "Renk", axis1Role: 2, axis2Name: "Beden", axis2Role: 1))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        AssertVariantAxesAreUnique(product.Id);

        var afterUpdate = await client.GetFromJsonAsync<ProductDto>(
            $"/api/panel/products/{product.Id}");
        afterUpdate!.Code.Should().Be(code);
        afterUpdate.Variants.Select(v => $"{v.Axis1Value}/{v.Axis2Value}")
            .Should().BeEquivalentTo(["Siyah/38", "Beyaz/40"]);

        // 2) Varyantın kendi eksen değeri değişti.
        (await client.PutAsJsonAsync(
            $"/api/panel/products/{product.Id}/variants/{beyaz.Id}",
            new { axis1Value = "Mavi", axis2Value = "42", isActive = true }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        AssertVariantAxesAreUnique(product.Id);

        // 3) Eksenler kapandı — geriye tek otomatik varyant kalır.
        foreach (var id in new[] { siyah.Id, beyaz.Id })
            (await client.DeleteAsync($"/api/panel/products/{product.Id}/variants/{id}"))
                .StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await PutProductAsync(client, afterUpdate))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        AssertVariantAxesAreUnique(product.Id);

        // 4) Ürün kodu hiç değişmedi; geriye eksensiz tek otomatik varyant kaldı.
        var final = await client.GetFromJsonAsync<ProductDto>(
            $"/api/panel/products/{product.Id}");
        final!.Code.Should().Be(code);
        final.Variants.Single().Axis1Value.Should().BeNull();
    }

    [Fact]
    public async Task Update_drops_the_auto_variant_when_an_axis_is_switched_on()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Tek kalem");
        product.Variants.Should().HaveCount(1);

        var resp = await client.PutAsJsonAsync($"/api/panel/products/{product.Id}", new
        {
            name = product.Name, categoryId = (Guid?)null,
            defaultPrice = product.DefaultPrice, cost = (decimal?)null,
            axis1Name = "Renk", axis1Role = 2,
            axis2Name = (string?)null, axis2Role = (int?)null,
        });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
        dto.Axis1Name.Should().Be("Renk");
        dto.Variants.Should().BeEmpty();
    }

    [Fact]
    public async Task Update_409_when_an_axis_is_switched_off_while_valued_variants_exist()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Renkli",
            axis1Name: "Renk", axis1Role: 2);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var entity = db.Products.Single(p => p.Id == product.Id);
            db.ProductVariants.Add(new ProductVariant
            {
                Id = Guid.NewGuid(), LicenseId = entity.LicenseId, ProductId = entity.Id,
                Axis1Value = "Siyah", IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var resp = await client.PutAsJsonAsync($"/api/panel/products/{product.Id}", new
        {
            name = product.Name, categoryId = (Guid?)null,
            defaultPrice = product.DefaultPrice, cost = (decimal?)null,
            axis1Name = (string?)null, axis1Role = (int?)null,
            axis2Name = (string?)null, axis2Role = (int?)null,
        });

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("axis-in-use");
    }

    [Fact]
    public async Task Update_409_when_an_axis_is_renamed_while_valued_variants_exist()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Renkli",
            axis1Name: "Renk", axis1Role: 2);
        await PostVariantAsync(client, product.Id, axis1Value: "Siyah");

        var resp = await PutProductAsync(client, product,
            axis1Name: "Beden", axis1Role: 2);

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("axis-in-use");

        var after = await client.GetFromJsonAsync<ProductDto>(
            $"/api/panel/products/{product.Id}");
        after!.Axis1Name.Should().Be("Renk");
        after.Variants.Single().Axis1Value.Should().Be("Siyah");
    }

    [Fact]
    public async Task Update_409_when_the_two_axes_are_swapped_while_valued_variants_exist()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Çift eksenli",
            axis1Name: "Renk", axis1Role: 2, axis2Name: "Beden", axis2Role: 1);
        await PostVariantAsync(client, product.Id, axis1Value: "Siyah", axis2Value: "38");

        var resp = await PutProductAsync(client, product,
            axis1Name: "Beden", axis1Role: 1, axis2Name: "Renk", axis2Role: 2);

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("axis-in-use");

        var after = await client.GetFromJsonAsync<ProductDto>(
            $"/api/panel/products/{product.Id}");
        after!.Axis1Name.Should().Be("Renk");
        after.Axis2Name.Should().Be("Beden");
    }

    [Fact]
    public async Task Update_409_when_an_axis_role_changes_while_valued_variants_exist()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Rol değişimi",
            axis1Name: "Renk", axis1Role: 2);
        await PostVariantAsync(client, product.Id, axis1Value: "Siyah");

        var resp = await PutProductAsync(client, product,
            axis1Name: "Renk", axis1Role: 1);

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("axis-in-use");

        var after = await client.GetFromJsonAsync<ProductDto>(
            $"/api/panel/products/{product.Id}");
        after!.Axis1Role.Should().Be(2);
    }

    [Fact]
    public async Task Update_renames_the_axis_when_no_variant_carries_a_value()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Yeni kart",
            axis1Name: "Renkk", axis1Role: 2);

        var resp = await PutProductAsync(client, product,
            axis1Name: "Renk", axis1Role: 2);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
        dto.Axis1Name.Should().Be("Renk");
        dto.Variants.Should().BeEmpty();
    }

    [Fact]
    public async Task Update_swaps_the_axes_when_no_variant_carries_a_value()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Ters kurulmuş",
            axis1Name: "Renk", axis1Role: 2, axis2Name: "Beden", axis2Role: 1);

        var resp = await PutProductAsync(client, product,
            axis1Name: "Beden", axis1Role: 1, axis2Name: "Renk", axis2Role: 2);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
        dto.Axis1Name.Should().Be("Beden");
        dto.Axis1Role.Should().Be(1);
        dto.Axis2Name.Should().Be("Renk");
        dto.Axis2Role.Should().Be(2);
        dto.Variants.Should().BeEmpty();
    }

    [Fact]
    public async Task Update_changes_the_axis_role_when_no_variant_carries_a_value()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Rol düzeltme",
            axis1Name: "Renk", axis1Role: 2);

        var resp = await PutProductAsync(client, product,
            axis1Name: "Renk", axis1Role: 1);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
        dto.Axis1Role.Should().Be(1);
    }

    [Fact]
    public async Task Update_rebuilds_the_auto_variant_when_the_axis_is_switched_off_unused()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Eksen kapanıyor",
            axis1Name: "Renk", axis1Role: 2);

        var resp = await PutProductAsync(client, product);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
        dto.Axis1Name.Should().BeNull();
        dto.Axis1Role.Should().BeNull();
        dto.Variants.Single().Axis1Value.Should().BeNull();
        dto.Variants.Single().Barcode.Should().Be(BarcodeAllocator.Format(2));
        AssertVariantAxesAreUnique(product.Id);
    }

    /// <summary>
    /// Katı kuralın taşıdığı asıl risk: aynı eksen adlarını geri gönderen sıradan
    /// bir kaydetme (ad/fiyat düzeltme) yanlışlıkla 409'a düşerse gerçek
    /// kullanıcılar anında çarpar. Boşluk kırpma sonrası da no-op sayılmalı.
    /// </summary>
    [Fact]
    public async Task Update_with_an_unchanged_axis_payload_keeps_the_valued_variants()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Değişmeyen eksen",
            axis1Name: "Renk", axis1Role: 2, axis2Name: "Beden", axis2Role: 1);
        var variant = await PostVariantAsync(client, product.Id, "Siyah", "38");

        var resp = await PutProductAsync(client, product,
            axis1Name: "  Renk ", axis1Role: 2, axis2Name: "Beden ", axis2Role: 1);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
        dto.Axis1Name.Should().Be("Renk");
        dto.Axis2Name.Should().Be("Beden");
        dto.Variants.Single().Id.Should().Be(variant.Id);
        dto.Variants.Single().Axis1Value.Should().Be("Siyah");
        dto.Variants.Single().Axis2Value.Should().Be("38");
        AssertVariantAxesAreUnique(product.Id);
    }

    /// <summary>
    /// Deliğin ta kendisi: varyantlar silinince "dolu varyant" ve "stok hareketi"
    /// bekçilerinin ikisi de susuyor, ama yayın kodu satırı yerinde kalıyor. Yeni
    /// eksende aynı adlı bir değer açılsa eski kod sessizce başka bir kırılıma
    /// bağlanırdı — kod bir daha devredilemediği için geri dönüşü yok.
    /// </summary>
    [Fact]
    public async Task Update_409_when_the_axis_changes_while_broadcast_codes_exist()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Yayın kodlu",
            axis1Name: "Renk", axis1Role: 1);
        var variant = await PostVariantAsync(client, product.Id, axis1Value: "Siyah");

        var assigned = await client.PutAsJsonAsync(
            $"/api/panel/products/{product.Id}/broadcast-codes",
            new { sellerAxisValue = "Siyah", code = "ATEŞ" });
        assigned.StatusCode.Should().Be(HttpStatusCode.OK);

        var removed = await client.DeleteAsync(
            $"/api/panel/products/{product.Id}/variants/{variant.Id}");
        removed.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var resp = await PutProductAsync(client, product,
            axis1Name: "Model", axis1Role: 1);

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("axis-in-use-broadcast-codes");

        var after = await client.GetFromJsonAsync<ProductDto>(
            $"/api/panel/products/{product.Id}");
        after!.Axis1Name.Should().Be("Renk");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.ProductBroadcastCodes.Single(x => x.ProductId == product.Id)
            .SellerAxisValue.Should().Be("Siyah");
    }

    /// <summary>
    /// Bekçinin normal yolu kırmadığının kanıtı: kodu olmayan varyantsız kartta
    /// eksen adı hâlâ değiştirilebilir.
    /// </summary>
    [Fact]
    public async Task Update_changes_the_axis_when_the_product_has_no_broadcast_code()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Kodsuz kart",
            axis1Name: "Renk", axis1Role: 1);
        product.Variants.Should().BeEmpty();

        var resp = await PutProductAsync(client, product,
            axis1Name: "Model", axis1Role: 1);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await resp.Content.ReadFromJsonAsync<ProductDto>())!;
        dto.Axis1Name.Should().Be("Model");
        dto.Axis1Role.Should().Be(1);
    }

    [Fact]
    public async Task Delete_removes_the_product_and_its_variants()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Silinecek");

        var resp = await client.DeleteAsync($"/api/panel/products/{product.Id}");

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Products.Any(p => p.Id == product.Id).Should().BeFalse();
        db.ProductVariants.Any(v => v.ProductId == product.Id).Should().BeFalse();
    }

    /// <summary>
    /// Fotoğraf iliştirir: panelin R2'ye yaptığı PUT'un yerine depo seed'i geçer,
    /// sonra gerçek Attach ucu çağrılır. Anahtarı döner.
    /// </summary>
    private async Task<string> AttachPhotoAsync(HttpClient client, Guid productId)
    {
        var upload = await client.PostAsJsonAsync(
            $"/api/panel/products/{productId}/photos/upload-url",
            new { contentType = "image/jpeg", sizeBytes = 120_000 });
        upload.StatusCode.Should().Be(HttpStatusCode.OK);
        var key = (await upload.Content
            .ReadFromJsonAsync<UploadUrlDto>())!.ObjectKey;

        _factory.BroadcastMedia.Seed(key, 120_000, "image/jpeg");

        var attach = await client.PostAsJsonAsync(
            $"/api/panel/products/{productId}/photos",
            new { objectKey = key, width = 800, height = 800 });
        attach.StatusCode.Should().Be(HttpStatusCode.Created);
        return key;
    }

    private sealed record UploadUrlDto(string ObjectKey, string UploadUrl);

    [Fact]
    public async Task Delete_also_removes_the_photo_object_from_storage()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Fotoğraflı silinecek");
        var key = await AttachPhotoAsync(client, product.Id);

        var resp = await client.DeleteAsync($"/api/panel/products/{product.Id}");

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _factory.BroadcastMedia.DeleteCalls.Should().Contain(key);
        (await _factory.BroadcastMedia.HeadAsync(key)).Should().BeNull();
    }

    [Fact]
    public async Task Delete_does_not_touch_storage_when_the_product_has_no_photo()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Fotoğrafsız silinecek");
        var before = _factory.BroadcastMedia.DeleteCalls.Count;

        var resp = await client.DeleteAsync($"/api/panel/products/{product.Id}");

        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);
        _factory.BroadcastMedia.DeleteCalls.Count.Should().Be(before,
            "fotoğrafsız üründe depoya hiç silme çağrısı gitmemeli");
    }

    [Fact]
    public async Task Shelf_location_is_saved_trimmed_and_blank_becomes_null()
    {
        var (client, _) = await SeedAsync();

        var created = await client.PostAsJsonAsync("/api/panel/products", new
        {
            name = "Raflı Ürün", defaultPrice = 10m, shelfLocation = "  A-3 / 2  ",
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var dto = (await created.Content.ReadFromJsonAsync<ProductDto>())!;

        dto.ShelfLocation.Should().Be("A-3 / 2");

        var cleared = await client.PutAsJsonAsync($"/api/panel/products/{dto.Id}", new
        {
            name = "Raflı Ürün", defaultPrice = 10m, shelfLocation = "   ",
        });
        cleared.StatusCode.Should().Be(HttpStatusCode.OK);
        (await cleared.Content.ReadFromJsonAsync<ProductDto>())!
            .ShelfLocation.Should().BeNull();
    }

    [Fact]
    public async Task Shelf_location_longer_than_the_column_is_rejected()
    {
        var (client, _) = await SeedAsync();

        var resp = await client.PostAsJsonAsync("/api/panel/products", new
        {
            name = "Uzun Raf", defaultPrice = 10m,
            shelfLocation = new string('R', CatalogLimits.ShelfLocation + 1),
        });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await HasValidationErrorAsync(resp, "ShelfLocation")).Should().BeTrue();
    }

    private sealed record AxisValues(string Name, List<string> Values);

    [Fact]
    public async Task Axis_values_returns_distinct_values_used_under_the_same_axis_name()
    {
        var (client, _) = await SeedAsync();

        var tisort = await CreateProductAsync(client, "Tişört",
            axis1Name: "Renk", axis1Role: 1, axis2Name: "Beden", axis2Role: 2);
        foreach (var (renk, beden) in new[] { ("Siyah", "M"), ("Beyaz", "L") })
            (await client.PostAsJsonAsync($"/api/panel/products/{tisort.Id}/variants",
                new { axis1Value = renk, axis2Value = beden, isActive = true }))
                .StatusCode.Should().Be(HttpStatusCode.Created);

        var gomlek = await CreateProductAsync(client, "Gömlek",
            axis1Name: "Beden", axis1Role: 2);
        (await client.PostAsJsonAsync($"/api/panel/products/{gomlek.Id}/variants",
            new { axis1Value = "XL", isActive = true }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var resp = await client.GetFromJsonAsync<AxisValues>(
            "/api/panel/products/axis-values?name=Beden");

        resp!.Values.Should().BeEquivalentTo(new[] { "M", "L", "XL" },
            "eksen adı hangi slotta olursa olsun değerler tek listede toplanmalı");
    }

    [Fact]
    public async Task Axis_values_needs_a_name()
    {
        var (client, _) = await SeedAsync();

        var resp = await client.GetAsync("/api/panel/products/axis-values?name=  ");

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(resp)).Should().Be("missing-axis-name");
    }

    /// <summary>
    /// Öneriler kiracı sınırını aşmamalı. Eksen adları jenerik ("Beden"), yani
    /// iki lisansın aynı adı kullanması kural değil istisna değil — sızıntı
    /// olsaydı bir mağaza diğerinin beden/renk listesini görürdü.
    /// </summary>
    [Fact]
    public async Task Axis_values_never_leaks_another_tenants_values()
    {
        var (clientA, _) = await SeedAsync();
        var mine = await CreateProductAsync(clientA, "Tişört",
            axis1Name: "Beden", axis1Role: 2);
        (await clientA.PostAsJsonAsync($"/api/panel/products/{mine.Id}/variants",
            new { axis1Value = "M", isActive = true }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var (clientB, _) = await SeedAsync();
        var theirs = await CreateProductAsync(clientB, "Gömlek",
            axis1Name: "Beden", axis1Role: 2);
        (await clientB.PostAsJsonAsync($"/api/panel/products/{theirs.Id}/variants",
            new { axis1Value = "XXL", isActive = true }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var resp = await clientA.GetFromJsonAsync<AxisValues>(
            "/api/panel/products/axis-values?name=Beden");

        resp!.Values.Should().BeEquivalentTo(new[] { "M" });
    }

    [Fact]
    public async Task Varyantlar_BedenSirasinda_KartVeStokGorunumu()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Örnek Elbise", axis1Name: "Beden", axis1Role: 2);
        var items = new[] { "XL", "10", "M", "4", "S", "L" }.Select(v => new { axis1Value = v, isActive = true });
        (await client.PostAsJsonAsync($"/api/panel/products/{product.Id}/variants/bulk", new { items }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        string[] beklenen = ["S", "M", "L", "XL", "4", "10"];

        (await client.GetFromJsonAsync<ProductDto>($"/api/panel/products/{product.Id}"))!
            .Variants.Select(v => v.Axis1Value).Should().Equal(beklenen);
        (await client.GetFromJsonAsync<JsonElement>($"/api/panel/products/{product.Id}?view=stock"))
            .GetProperty("variants").EnumerateArray().Select(v => v.GetProperty("axis1Value").GetString())
            .Should().Equal(beklenen);
    }

    [Fact]
    public async Task OneriCipleri_BedenSirasiylaKesin()
    {
        var (client, _) = await SeedAsync();
        async Task CardAsync(string name, string axis, int role, params string[] values)
        {
            var card = await CreateProductAsync(client, name, axis1Name: axis, axis1Role: role);
            (await client.PostAsJsonAsync($"/api/panel/products/{card.Id}/variants/bulk",
                new { items = values.Select(v => new { axis1Value = v, isActive = true }) })).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        await CardAsync("Örnek Elbise", "Beden", 2, "XL", "10", "M", "4", "S", "L");
        await CardAsync("Örnek Şal", "Renk", 1, "Şarap", "Zeytin", "Çivit", "Kırmızı", "Koyu Mavi");

        (await client.GetFromJsonAsync<AxisValues>("/api/panel/products/axis-values?name=Beden"))!.Values
            .Should().BeEquivalentTo(new[] { "S", "M", "L", "XL", "4", "10" }, o => o.WithStrictOrdering());
        (await client.GetFromJsonAsync<AxisValues>("/api/panel/products/axis-values?name=Renk"))!.Values
            .Should().BeEquivalentTo(new[] { "Çivit", "Kırmızı", "Koyu Mavi", "Şarap", "Zeytin" }, o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task Product_without_photos_has_no_cover_and_an_empty_gallery()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Kapaksız");

        var page = await client.GetFromJsonAsync<ProductPage>("/api/panel/products");
        page!.Items.Single(i => i.Id == product.Id).CoverUrl.Should().BeNull();

        var detail = await client.GetFromJsonAsync<ProductDto>(
            $"/api/panel/products/{product.Id}");
        detail!.Photos.Should().BeEmpty();
    }

    [Fact]
    public async Task Product_with_photos_has_cover_url_in_list_and_sorted_gallery_in_detail()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Fotoğraflı galeri");

        // İki fotoğraf ekle — AttachPhotoAsync her seferinde yeni bir anahtar üretir.
        var key0 = await AttachPhotoAsync(client, product.Id);
        var key1 = await AttachPhotoAsync(client, product.Id);

        // Liste satırında CoverUrl dolu olmalı (SortOrder = 0 olan fotoğrafın URL'si).
        var page = await client.GetFromJsonAsync<ProductPage>("/api/panel/products");
        var row = page!.Items.Single(i => i.Id == product.Id);
        row.CoverUrl.Should().NotBeNullOrEmpty("kapak URL'si dolu olmalı");

        // Detayda Photos listesi iki eleman, SortOrder 0 ve 1 sırasıyla.
        var detail = await client.GetFromJsonAsync<ProductDto>(
            $"/api/panel/products/{product.Id}");
        detail!.Photos.Should().HaveCount(2);
        detail.Photos[0].SortOrder.Should().Be(0);
        detail.Photos[1].SortOrder.Should().Be(1);
        detail.Photos[0].Url.Should().NotBeNullOrEmpty();
        detail.Photos[1].Url.Should().NotBeNullOrEmpty();
    }

    /// <summary>
    /// Kod artık istemciden gelmiyor: gövdede kod alanı YOK, sunucu üretiyor.
    /// İkinci ürün sıradaki numarayı almalı — aynı kodu alsalardı yayın
    /// eşleştirmesi iki ürün arasında salınırdı.
    /// </summary>
    [Fact]
    public async Task Created_products_get_sequential_system_codes()
    {
        var (client, _) = await SeedAsync();

        var first = await client.PostAsJsonAsync("/api/panel/products", new
        {
            name = "Birinci", defaultPrice = 100m,
        });
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        var firstDto = await first.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();

        var second = await client.PostAsJsonAsync("/api/panel/products", new
        {
            name = "İkinci", defaultPrice = 100m,
        });
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        var secondDto = await second.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();

        var firstCode = firstDto.GetProperty("code").GetString()!;
        var secondCode = secondDto.GetProperty("code").GetString()!;

        firstCode.Should().MatchRegex("^SK[0-9]{5,}$");
        secondCode.Should().MatchRegex("^SK[0-9]{5,}$");
        secondCode.Should().NotBe(firstCode);
    }

    /// <summary>
    /// Kod ucu emekli: panel artık "sıradaki kod"u sormuyor, kaydederken
    /// öğreniyor.
    /// </summary>
    [Fact]
    public async Task Next_code_endpoint_is_gone()
    {
        var (client, _) = await SeedAsync();

        var res = await client.GetAsync("/api/panel/products/next-code");

        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Depoda barkod okutucusu var: operatör ürünü adıyla aramak yerine eldeki
    /// parçayı okutuyor; okutucu metni arama kutusuna yazıyor. Barkod araması
    /// çalışmasa okutucu panelde ölü olur.
    ///
    /// Barkod NORMALİZE EDİLMEZ — yük opak ASCII, birebir eşleşmeli. Bu yüzden
    /// karşılaştırma normalize edilmiş `needle` üzerinden değil, ham sorguyla
    /// yapılıyor.
    /// </summary>
    [Fact]
    public async Task Arama_varyant_barkoduyla_da_eslesir()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Barkotlu Ürün",
            axis1Name: "Renk", axis1Role: 2);

        var variantResp = await client.PostAsJsonAsync(
            $"/api/panel/products/{product.Id}/variants",
            new { axis1Value = "Siyah", axis2Value = (string?)null,
                  isActive = true, barcode = "8690000000017" });
        variantResp.StatusCode.Should().Be(HttpStatusCode.Created);

        var res = await client.GetAsync("/api/panel/products?q=8690000000017");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await res.Content.ReadFromJsonAsync<ProductPage>();
        body!.Items.Should().ContainSingle().Which.Id.Should().Be(product.Id);
    }

    /// <summary>
    /// Barkod eşleşmesi TAM: ad ve kod gibi <c>Contains</c> değil. Okutucu
    /// numaranın tamamını yazar, yarımını değil; parça eşleşmesi açılsaydı
    /// tek okutma birbiriyle ilgisiz ürünleri getirebilirdi. Bu test
    /// sözleşmeyi çiviliyor — biri "kullanıcı yarım yazıyor" diye
    /// <c>Contains</c>'e çevirirse burada yakalanır.
    /// </summary>
    [Fact]
    public async Task Yarim_barkod_urunu_getirmez()
    {
        var (client, _) = await SeedAsync();
        var product = await CreateProductAsync(client, "Barkotlu Ürün",
            axis1Name: "Renk", axis1Role: 2);

        var variantResp = await client.PostAsJsonAsync(
            $"/api/panel/products/{product.Id}/variants",
            new { axis1Value = "Siyah", axis2Value = (string?)null,
                  isActive = true, barcode = "8690000000017" });
        variantResp.StatusCode.Should().Be(HttpStatusCode.Created);

        var res = await client.GetAsync("/api/panel/products?q=869000");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await res.Content.ReadFromJsonAsync<ProductPage>();
        body!.Items.Should().BeEmpty();
    }
}
