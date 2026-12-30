using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Ürün barkodunun panel HTTP davranışı, bayrak açık (tasarım §5.3–§5.6): numara ne zaman verilir, satırlar ne zaman
/// silinir. InMemory; yarış, kilit ve harmanlama iddiaları <c>AutoBarcodeRelationalTests</c>'tedir. Her test kendi
/// dükkânını açar (<see cref="PanelProductCompleteTests.OpenShopAsync"/>): sayaç lisans başına, numaralar 1'den başlar.
/// </summary>
public sealed class PanelProductBarcodesTests(ProductBarcodesApiFactory factory) : IClassFixture<ProductBarcodesApiFactory>
{
    private const string Products = "/api/panel/products";

    [Fact]
    public async Task UrunKaydi_SaticiEkseniYoksaTekNumara_SaticiEksenliVaryantsizAlmaz()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var plain = await CreateAsync(shop.Owner, "Örnek Şal");
        var sized = await CreateAsync(shop.Owner, "Örnek Elbise", "Beden", 2);
        var colored = await CreateAsync(shop.Owner, "Örnek Etek", "Renk", 1);
        plain.GetProperty("variants")[0].GetProperty("barcode").GetString().Should().Be(BarcodeAllocator.Format(1));   // otomatik satır ürün barkodu değil
        (await RowsAsync(Id(plain))).Should().Equal(("", (string?)null, BarcodeAllocator.Format(2)));
        (await RowsAsync(Id(sized))).Should().Equal(("", (string?)null, BarcodeAllocator.Format(3)));
        (await RowsAsync(Id(colored))).Should().BeEmpty();
        (await NextAsync(shop.LicenseId)).Should().Be(4);
    }

    [Fact]
    public async Task Guncelleme_EksikBosHedefiTamamlar_SonrakiGuncellemeAyirmaz()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var old = await SeedProductAsync(shop.LicenseId, "ESKI-ELBISE", "Örnek Elbise", "Beden", AxisRole.Viewer);   // özellikten önce açılmış kart
        var card = await GetAsync(shop.Owner, old);
        (await PutAxesAsync(shop.Owner, card, "Beden", 2)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PutAxesAsync(shop.Owner, card, "Beden", 2)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowsAsync(old)).Should().Equal(("", (string?)null, BarcodeAllocator.Format(1)));
        (await NextAsync(shop.LicenseId)).Should().Be(2);
    }

    [Fact]
    public async Task EksenKapatma_OtomatikSatirVeBosHedef_TekAyirma()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var colored = await CreateAsync(shop.Owner, "Örnek Etek", "Renk", 1);
        var closed = await PutAxesAsync(shop.Owner, colored, null, null);
        closed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await closed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("variants")[0].GetProperty("barcode").GetString()
            .Should().Be(BarcodeAllocator.Format(1));
        (await RowsAsync(Id(colored))).Should().Equal(("", (string?)null, BarcodeAllocator.Format(2)));
    }

    [Fact]
    public async Task ArsivdenCikarma_NumaraVermez_UrunSilme_SatirlariSiler()
    {
        var shop = await PanelProductCompleteTests.OpenShopAsync(factory);
        var archived = await SeedProductAsync(shop.LicenseId, "ESKI-SAL", "Örnek Şal", archived: true);
        (await shop.Owner.PostAsync($"/api/panel/products/{archived}/unarchive", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowsAsync(archived)).Should().BeEmpty();
        (await NextAsync(shop.LicenseId)).Should().BeNull();
        var plain = await CreateAsync(shop.Owner, "Örnek Etek");
        (await RowsAsync(Id(plain))).Should().ContainSingle();                            // silme iddiası boş tabloda geçmesin
        (await shop.Owner.DeleteAsync($"/api/panel/products/{Id(plain)}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RowsAsync(Id(plain))).Should().BeEmpty();
    }

    // ---- dosyaya özel yardımcılar (HTTP olanlar sahip istemcisiyle; beden ekleme isActive = true) ----

    /// <summary>Yanıt gövdesinin <c>id</c> alanı (kart ya da beden).</summary>
    private static Guid Id(JsonElement body) => body.GetProperty("id").GetGuid();

    /// <summary>Kart açar ve 201 bekler; gövdeyi döner. Rol sayıyla: 1 satıcı, 2 izleyici.</summary>
    private static async Task<JsonElement> CreateAsync(
        HttpClient owner, string name, string? axis1 = null, int? role1 = null, string? axis2 = null, int? role2 = null)
    {
        using var resp = await owner.PostAsJsonAsync(Products, new
        {
            name, categoryId = (Guid?)null, defaultPrice = 100m,
            axis1Name = axis1, axis1Role = role1, axis2Name = axis2, axis2Role = role2,
        });
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Created, raw);
        return JsonSerializer.Deserialize<JsonElement>(raw);
    }

    /// <summary>Tekli beden ekleme; barkod boşsa sunucu verir.</summary>
    private static Task<HttpResponseMessage> AddAsync(
        HttpClient owner, Guid productId, string axis1, string? axis2 = null, string? barcode = null) =>
        owner.PostAsJsonAsync($"{Products}/{productId}/variants",
            new { axis1Value = axis1, axis2Value = axis2, isActive = true, barcode });

    /// <summary>Toplu beden ekleme, satırlar verilen sırayla.</summary>
    private static Task<HttpResponseMessage> BulkAsync(
        HttpClient owner, Guid productId, params (string Axis1, string? Axis2, string? Barcode)[] items) =>
        owner.PostAsJsonAsync($"{Products}/{productId}/variants/bulk", new
        {
            items = items.Select(i => new { axis1Value = i.Axis1, axis2Value = i.Axis2, isActive = true, barcode = i.Barcode }).ToArray(),
        });

    /// <summary>Beden güncelleme; gövde bütün alanları taşır.</summary>
    private static Task<HttpResponseMessage> PutVariantAsync(
        HttpClient owner, Guid productId, Guid variantId, string? axis1, string? axis2, bool isActive, string? barcode) =>
        owner.PutAsJsonAsync($"{Products}/{productId}/variants/{variantId}",
            new { axis1Value = axis1, axis2Value = axis2, isActive, barcode });

    /// <summary>Kart güncelleme: ad, kategori ve fiyat karttan, eksenler verilenle.</summary>
    private static Task<HttpResponseMessage> PutAxesAsync(
        HttpClient owner, JsonElement card, string? axis1, int? role1, string? axis2 = null, int? role2 = null) =>
        owner.PutAsJsonAsync($"{Products}/{Id(card)}", new
        {
            name = card.GetProperty("name").GetString(),
            categoryId = card.GetProperty("categoryId").Deserialize<Guid?>(),
            defaultPrice = card.GetProperty("defaultPrice").GetDecimal(),
            axis1Name = axis1, axis1Role = role1, axis2Name = axis2, axis2Role = role2,
        });

    /// <summary>Kartın katalog görünümü; 200 bekler.</summary>
    private static async Task<JsonElement> GetAsync(HttpClient owner, Guid productId)
    {
        using var resp = await owner.GetAsync($"{Products}/{productId}");
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        return JsonSerializer.Deserialize<JsonElement>(raw);
    }

    /// <summary>Durum, <c>title</c> ve <c>detail</c> birebir.</summary>
    private static async Task ExpectAsync(HttpResponseMessage resp, int status, string title, string detail)
    {
        using (resp)
        {
            var raw = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var value) ? value.GetString() : null;
            ((int)resp.StatusCode, Text("title"), Text("detail")).Should().Be((status, title, detail), raw);
        }
    }

    /// <summary>Ürünün hedef satırları veritabanından, numaraya göre: (eksen adı, ham değer, numara).</summary>
    private async Task<(string Name, string? Value, string Barcode)[]> RowsAsync(Guid productId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var rows = await db.ProductTargetBarcodes.AsNoTracking()
            .Where(t => t.ProductId == productId)
            .Select(t => new { t.SellerAxisName, t.SellerAxisValue, t.Barcode })
            .ToListAsync();
        return rows
            .OrderBy(r => r.Barcode, StringComparer.Ordinal)
            .Select(r => (r.SellerAxisName, r.SellerAxisValue, r.Barcode))
            .ToArray();
    }

    /// <summary>Lisans sayacının sıradaki numarası; sayaç satırı yoksa <c>null</c>.</summary>
    private async Task<long?> NextAsync(Guid licenseId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.BarcodeCounters.AsNoTracking()
            .Where(c => c.LicenseId == licenseId)
            .Select(c => (long?)c.Next)
            .SingleOrDefaultAsync();
    }

    /// <summary>
    /// Veritabanına doğrudan, varyantsız ve hedef satırsız kart: özellikten önce açılmış kart gibi. Kod rakamsız
    /// verilir (ör. "ESKI-SAL"), aramaya karışmasın.
    /// </summary>
    private async Task<Guid> SeedProductAsync(
        Guid licenseId, string code, string name, string? axis1 = null, AxisRole? role1 = null, bool archived = false)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var product = new Product
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Code = code, Name = name, DefaultPrice = 100m,
            Axis1Name = axis1, Axis1Role = role1,
            IsArchived = archived, ArchivedAt = archived ? now : null, CreatedAt = now, UpdatedAt = now,
        };
        db.Products.Add(product);
        await db.SaveChangesAsync();
        return product.Id;
    }

    /// <summary>Hedef satırları doğrudan: verilen eksen adı ve ham değerle, numara <see cref="BarcodeAllocator.Format"/>(N).</summary>
    private async Task SeedRowsAsync(Guid licenseId, Guid productId, params (string Name, string? Value, int N)[] rows)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        db.ProductTargetBarcodes.AddRange(rows.Select(r => new ProductTargetBarcode
        {
            LicenseId = licenseId, ProductId = productId, SellerAxisName = r.Name, SellerAxisValue = r.Value,
            Barcode = BarcodeAllocator.Format(r.N), CreatedAt = now,
        }));
        await db.SaveChangesAsync();
    }
}
