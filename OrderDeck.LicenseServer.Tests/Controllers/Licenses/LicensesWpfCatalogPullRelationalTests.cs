using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// Masaüstü katalog çekmesi gerçek SQL Server'da (ürün barkodu tasarımı §5.6): kart, varyantları, yayın kodları ve ürün
/// barkodu satırları tek projeksiyonda, aynı deyimde okunur. InMemory sorgu çevirisini sınamaz; üç kardeş koleksiyonlu
/// şekil (tek sorguda satırlar çarpılır) burada SQL'e çevrilir. Satırlar bayrak kapalıyken de (üretim varsayılanı)
/// okunur; o zaman alan telde yoktur. Her koleksiyon çarpımdan bağımsız, bir kez gelmeli. Testcontainers kullandığı
/// için canlı yayın sırasında ÇALIŞTIRILMAZ.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class LicensesWpfCatalogPullRelationalTests(SqlServerContainerFixture sql)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cekme_UcKardesKoleksiyon_SqlServerdaHerSatirBirKez(bool enabled)
    {
        await using var factory = new PullFactory(await sql.CreateDatabaseAsync(), enabled);
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        // colored ("RNK1", Renk satıcı + Beden izleyici; 2 renk × 2 beden, Kırmızı'nın yayın kodu), plain ("TEK1", eksensiz,
        // otomatik satır). Satırlar: colored (Renk,Mavi,2), (Renk,Kırmızı,1); plain ("",null,3).
        var licenseId = Guid.NewGuid();
        var (colored, plain) = (Guid.NewGuid(), Guid.NewGuid());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Database.IsSqlServer().Should().BeTrue();
            var now = DateTimeOffset.UtcNow;
            db.Licenses.Add(new License
            {
                Id = licenseId, CustomerId = customerId, LicenseKey = $"test-{Guid.NewGuid():N}",
                SkuCode = "STD", ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
            });
            db.Products.AddRange(
                new Product { Id = colored, LicenseId = licenseId, Code = "RNK1", Name = "Örnek Renkli Elbise", DefaultPrice = 50m,
                    Axis1Name = "Renk", Axis1Role = AxisRole.Seller, Axis2Name = "Beden", Axis2Role = AxisRole.Viewer,
                    CreatedAt = now, UpdatedAt = now },
                new Product { Id = plain, LicenseId = licenseId, Code = "TEK1", Name = "Örnek Tek Ürün", DefaultPrice = 50m,
                    CreatedAt = now, UpdatedAt = now });
            foreach (var (productId, color, size) in new (Guid, string?, string?)[]
                     {
                         (colored, "Mavi", "M"), (colored, "Kırmızı", "M"), (colored, "Mavi", "S"), (colored, "Kırmızı", "S"),
                         (plain, null, null),
                     })
                db.ProductVariants.Add(new ProductVariant
                {
                    Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = productId, Axis1Value = color, Axis2Value = size,
                    Barcode = $"v-{Guid.NewGuid():N}", IsActive = true, CreatedAt = now, UpdatedAt = now,
                });
            db.ProductBroadcastCodes.Add(new ProductBroadcastCode
            {
                Id = Guid.NewGuid(), LicenseId = licenseId, ProductId = colored, SellerAxisValue = "Kırmızı", Code = "NAR", CreatedAt = now,
            });
            foreach (var (productId, name, value, n) in new (Guid, string, string?, int)[]
                     {
                         (colored, "Renk", "Mavi", 2), (colored, "Renk", "Kırmızı", 1), (plain, "", null, 3),
                     })
                db.ProductTargetBarcodes.Add(new ProductTargetBarcode
                {
                    LicenseId = licenseId, ProductId = productId, SellerAxisName = name, SellerAxisValue = value,
                    Barcode = BarcodeAllocator.Format(n), CreatedAt = now,
                });
            await db.SaveChangesAsync();
        }

        var raw = await client.GetStringAsync($"/api/v1/licenses/{licenseId}/catalog/products");
        var rows = JsonSerializer.Deserialize<List<JsonElement>>(raw)!;
        rows.Select(r => r.GetProperty("id").GetGuid()).Should().BeEquivalentTo([colored, plain]);
        JsonElement Card(Guid id) => rows.Single(r => r.GetProperty("id").GetGuid() == id);
        Card(colored).GetProperty("variants").EnumerateArray()
            .Select(v => $"{v.GetProperty("axis1Value").GetString()}/{v.GetProperty("axis2Value").GetString()}")
            .Should().Equal("Kırmızı/S", "Kırmızı/M", "Mavi/S", "Mavi/M");
        Card(colored).GetProperty("broadcastCodes").EnumerateArray().Select(c => c.GetProperty("code").GetString())
            .Should().Equal("NAR");
        Card(plain).GetProperty("variants").GetArrayLength().Should().Be(1);
        Card(plain).GetProperty("broadcastCodes").GetArrayLength().Should().Be(0);

        if (!enabled)
        {
            raw.Should().NotContain("productBarcodes");
            return;
        }

        static (string?, string)[] Of(JsonElement card) => card.GetProperty("productBarcodes").EnumerateArray()
            .Select(b => (b.GetProperty("sellerAxisValue").GetString(), b.GetProperty("barcode").GetString()!)).ToArray();
        Of(Card(colored)).Should().Equal(("Kırmızı", BarcodeAllocator.Format(1)), ("Mavi", BarcodeAllocator.Format(2)));
        Of(Card(plain)).Should().Equal(((string?)null, BarcodeAllocator.Format(3)));
    }

    /// <summary><see cref="RelationalApiFactory"/>, ürün barkodu bayrağı verilen değerle (kapalıda da açıkça "false").</summary>
    private sealed class PullFactory(string connectionString, bool enabled) : RelationalApiFactory(connectionString)
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?>(base.ExtraConfig) { [ProductBarcodeOptions.EnabledKey] = enabled ? "true" : "false" };
    }
}
