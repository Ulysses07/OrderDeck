using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.Shared.Text;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Catalog;

/// <summary>
/// Ürün barkodunun "canlı satır" kuralı: saf, veritabanısız. Panel DTO'su,
/// masaüstü çekmesi, arama ve iade aynı yardımcıyı kullanır.
/// </summary>
public class ProductBarcodeRulesTests
{
    private static readonly Guid Lisans = Guid.NewGuid();
    private static Product Urun(string? a1, AxisRole? r1, string? a2, AxisRole? r2, params (string? Bir, string? Iki)[] bedenler)
    {
        var p = new Product { Id = Guid.NewGuid(), LicenseId = Lisans, Name = "Örnek Etek", Axis1Name = a1, Axis1Role = r1, Axis2Name = a2, Axis2Role = r2 };
        p.Variants.AddRange(bedenler.Select(b => new ProductVariant { Id = Guid.NewGuid(), LicenseId = Lisans, ProductId = p.Id,
            Axis1Value = b.Bir, Axis2Value = b.Iki, Barcode = $"v-{Guid.NewGuid():N}" }));
        return p;
    }
    private static ProductTargetBarcode Satir(Product p, string ad, string? deger, int n) => new() { LicenseId = Lisans, ProductId = p.Id,
        SellerAxisName = ad, SellerAxisValue = deger, SellerAxisValueNorm = SearchNormalizer.Normalize(deger), Barcode = BarcodeAllocator.Format(n) };

    [Fact]
    public void SaticiEkseni_AdliVeRoluSatici()
    {
        Product.SellerAxisOf("Renk", AxisRole.Seller, "Beden", AxisRole.Viewer).Should().Be(1);
        Product.SellerAxisOf("Beden", AxisRole.Viewer, "Renk", AxisRole.Seller).Should().Be(2);
        Product.SellerAxisOf(null, AxisRole.Seller, null, null).Should().Be(0);
        ProductBarcodeRules.SellerAxisNameOf("Beden", AxisRole.Viewer, "Renk", AxisRole.Seller).Should().Be("Renk");
        ProductBarcodeRules.SellerAxisNameOf("Beden", AxisRole.Viewer, null, null).Should().Be("");
    }

    [Fact]
    public void Canli_SaticiEkseniYoksaYalnizBosAdliSatir()
    {
        var p = Urun("Beden", AxisRole.Viewer, null, null, ("S", null));
        var bos = Satir(p, "", null, 1);
        ProductBarcodeRules.Live(p, [bos, Satir(p, "Renk", "Kırmızı", 2)]).Should().Equal(bos);
    }

    [Fact]
    public void Canli_AdOrdinal_DegerHerhangiVaryantta_NormSirasiyla()
    {
        var p = Urun("Renk", AxisRole.Seller, "Beden", AxisRole.Viewer, ("kırmızı", "S"), ("Mavi", "M"), ("Çivit", "S"));
        p.Variants.Single(v => v.Axis1Value == "Çivit").IsActive = false;                  // etkin ya da pasif: tek varyantı pasif değer de canlı
        var (mavi, kirmizi, civit) = (Satir(p, "Renk", "Mavi", 3), Satir(p, "Renk", "kırmızı", 4), Satir(p, "Renk", "Çivit", 5));
        ProductTargetBarcode[] uyuyan = [Satir(p, "renk", "Mavi", 6), Satir(p, "Model", "Mavi", 7), Satir(p, "", null, 8)];
        ProductBarcodeRules.Live(p, [mavi, .. uyuyan, kirmizi, Satir(p, "Renk", "Yeşil", 9), civit]).Should().Equal(civit, kirmizi, mavi);
    }

    [Fact]
    public void Eksik_IlkYazimKazanir_VarOlanVeUyuyanSayilmaz()
    {
        var p = Urun("Renk", AxisRole.Seller, null, null);
        ProductBarcodeRules.MissingTargets(p, ["Kırmızı", "kırmızı", "mavi", "Yeşil", null, ""], [Satir(p, "Renk", "Mavi", 1), Satir(p, "Model", "Kırmızı", 2)])
            .Should().Equal("Kırmızı", "Yeşil");
        var bedenli = Urun("Beden", AxisRole.Viewer, null, null);
        ProductBarcodeRules.MissingTargets(bedenli, ["S"], []).Should().Equal(new string?[] { null });
        ProductBarcodeRules.MissingTargets(bedenli, ["S"], [Satir(bedenli, "", null, 3)]).Should().BeEmpty();
    }

    [Fact]
    public void YeniSatir_AdVeLisansUrundenDegerHam_NumaraNormla()
    {
        var now = DateTimeOffset.UtcNow;
        var p = Urun("Beden", AxisRole.Viewer, "Renk", AxisRole.Seller, ("S", "Kırmızı"));
        ProductBarcodeRules.NewRow(p, "Kırmızı", BarcodeAllocator.Format(7), now).Should().BeEquivalentTo(new { LicenseId = Lisans, ProductId = p.Id,
            SellerAxisName = "Renk", SellerAxisValue = "Kırmızı", Barcode = BarcodeAllocator.Format(7), CreatedAt = now });
        ProductBarcodeRules.NewRow(Urun(null, null, null, null), "Kırmızı", BarcodeAllocator.Format(8), now)
            .Should().BeEquivalentTo(new { SellerAxisName = "", SellerAxisValue = (string?)null });
        var live = ProductBarcodeRules.Live(p, [Satir(p, "Renk", "Kırmızı", 4)]);
        (ProductBarcodeRules.BarcodeOf(live, "KIRMIZI"), ProductBarcodeRules.BarcodeOf(live, "Mavi")).Should().Be((BarcodeAllocator.Format(4), (string?)null));
    }
}
