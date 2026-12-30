using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Tek ekrandan ürün girişinin iki ucu (tasarım §6.1): <c>POST /api/panel/products/complete</c> ve kart doğmadan
/// fotoğraf yükleme adresi <c>POST /api/panel/products/complete/photo-upload-url</c>. InMemory HTTP testleri; yarış,
/// kilit ve işlem iddiaları <c>PanelProductCompleteRelationalTests</c>'tedir. Ortak yardımcılar (dükkân açma, ret
/// beklentisi, doğrudan kart) burada durur, ilişkisel testler de kullanır.
/// </summary>
public sealed class PanelProductCompleteTests(OperatorPanelApiFactory factory) : IClassFixture<OperatorPanelApiFactory>
{
    internal const string Complete = "/api/panel/products/complete";
    internal const string UploadUrl = Complete + "/photo-upload-url";

    internal static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Etkin lisanslı sahip: istemcisi, müşteri kimliği ve lisansı.</summary>
    internal sealed record Shop(HttpClient Owner, Guid CustomerId, Guid LicenseId);

    /// <summary>Beklenen ProblemDetails: durum, <c>title</c>, uzantı <c>field</c> (null: alan yok) ve <c>detail</c>.</summary>
    internal sealed record Expected(HttpStatusCode Status, string Title, string? Field, string Detail);

    [Fact]
    public async Task FotografAdresi_KartDogmadanBuLisansinOnekindeYazmadan()
    {
        var shop = await OpenShopAsync(factory);
        var productId = Guid.NewGuid();
        var resp = await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId, contentType = "image/jpeg", sizeBytes = 1024 });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>(Web);
        var key = body.GetProperty("objectKey").GetString()!;
        key.Should().StartWith(BroadcastMediaKeys.ProductPhotoPrefix(shop.LicenseId, productId)).And.EndWith(".img");
        body.GetProperty("uploadUrl").GetString().Should().NotBeNullOrEmpty();
        factory.BroadcastMedia.UploadCalls.Should().Contain(new FakeBroadcastMediaStorage.UploadCall(key, "image/jpeg", 1024));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.Products.AnyAsync(p => p.Id == productId), await db.SalesCommandLogs.AnyAsync(c => c.CommandId == productId),
            await db.ProductPhotos.AnyAsync(p => p.ProductId == productId)).Should().Be((false, false, false));
    }

    [Fact]
    public async Task FotografAdresi_BuLisanstaKartVarsa409_BaskaLisansaBakilmaz()
    {
        var shop = await OpenShopAsync(factory);
        var other = await OpenShopAsync(factory);
        var mine = await SeedProductAsync(factory, shop.LicenseId, "Örnek Elbise");
        var theirs = await SeedProductAsync(factory, other.LicenseId, "Örnek Şal");
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = mine, contentType = "image/jpeg", sizeBytes = 1024 }),
            new(HttpStatusCode.Conflict, "product-exists", null, "Bu ürün zaten kaydedilmiş. Fotoğrafı ürün sayfasından ekle."));
        var foreign = await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = theirs, contentType = "image/png", sizeBytes = 1024 });
        foreign.StatusCode.Should().Be(HttpStatusCode.OK);
        (await foreign.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("objectKey").GetString()
            .Should().StartWith(BroadcastMediaKeys.ProductPhotoPrefix(shop.LicenseId, theirs));
    }

    [Fact]
    public async Task FotografAdresi_KimlikLisansTurVeBoyutRetleri()
    {
        var shop = await OpenShopAsync(factory);
        var kimlik = new Expected(HttpStatusCode.BadRequest, "invalid-product-id", "productId", "Kayıt kimliği eksik; ürün kaydedilmedi. Sayfayı yenileyip yeniden dene.");
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { contentType = "image/jpeg", sizeBytes = 1024 }), kimlik);
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = Guid.Empty, contentType = "image/jpeg", sizeBytes = 1024 }), kimlik);
        await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = Guid.NewGuid(), contentType = "image/gif", sizeBytes = 1024 }),
            new(HttpStatusCode.BadRequest, "unsupported-media-type", null, "Yalnız JPEG, PNG ve WebP kabul ediliyor."));
        foreach (var size in new[] { 0L, ProductPhotoRules.MaxSizeBytes + 1 })
            await ExpectAsync(await shop.Owner.PostAsJsonAsync(UploadUrl, new { productId = Guid.NewGuid(), contentType = "image/webp", sizeBytes = size }),
                new(HttpStatusCode.BadRequest, "file-too-large", null, "Fotoğraf en çok 5 MB olabilir."));
        var (unlicensed, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        await ExpectAsync(await unlicensed.PostAsJsonAsync(UploadUrl, new { productId = Guid.NewGuid(), contentType = "image/jpeg", sizeBytes = 1024 }),
            new(HttpStatusCode.BadRequest, "no-active-license", null, "Etkin lisans bulunamadı; ürün kaydedilmedi."));
    }

    [Fact]
    public async Task FotografAdresi_YalnizKatalogIster()
    {
        var shop = await OpenShopAsync(factory);
        var stock = await PanelMediaAccessTests.InviteAsync(factory, shop.Owner, PanelSection.Stock);
        var catalog = await PanelMediaAccessTests.InviteAsync(factory, shop.Owner, PanelSection.Catalog);
        var body = new { productId = Guid.NewGuid(), contentType = "image/jpeg", sizeBytes = 1024 };
        await ExpectAsync(await stock.Client.PostAsJsonAsync(UploadUrl, body),
            new(HttpStatusCode.Forbidden, "section-forbidden", null, "Bu bölüme erişim yetkin yok."));
        (await catalog.Client.PostAsJsonAsync(UploadUrl, body)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ---- ortak yardımcılar (ilişkisel testler de kullanır) ----

    /// <summary>
    /// Etkin lisanslı sahip. Sahip istemcisi panel sürüm başlığı göndermez: eşik yalnız elemana uygulanır
    /// (<c>PanelAccessFilter</c>).
    /// </summary>
    internal static async Task<Shop> OpenShopAsync(ApiFactory f)
    {
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(f);
        var licenseId = await PanelMediaAccessTests.AddLicenseAsync(f, customerId, DateTimeOffset.UtcNow.AddDays(-1));
        return new Shop(owner, customerId, licenseId);
    }

    /// <summary>Durum, <c>title</c> ve <c>detail</c> eşit; <c>field</c> uzantısı verilmişse eşit, verilmemişse yok.</summary>
    internal static async Task ExpectAsync(HttpResponseMessage resp, Expected e)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(e.Status, raw);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            root.GetProperty("title").GetString().Should().Be(e.Title, raw);
            root.GetProperty("detail").GetString().Should().Be(e.Detail, raw);
            if (e.Field is null)
                root.TryGetProperty("field", out _).Should().BeFalse(raw);
            else
                root.GetProperty("field").GetString().Should().Be(e.Field, raw);
        }
    }

    /// <summary>
    /// Veritabanına doğrudan, varyantsız kart. Kod <c>StockCodeSequence</c> deseninin (<c>SK…</c>) dışında kalır:
    /// lisansın SK sırası kaymaz.
    /// </summary>
    internal static async Task<Guid> SeedProductAsync(ApiFactory f, Guid licenseId, string name)
    {
        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Code = $"ORN-{Guid.NewGuid():N}"[..12], Name = name,
            DefaultPrice = 100m, CreatedAt = now, UpdatedAt = now,
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product.Id;
    }
}
