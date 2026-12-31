using System.Globalization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Services.Stock;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Catalog;

public class CatalogSharedRulesTests
{
    [Theory]
    [InlineData(null, BroadcastCodeFormat.Blank, "")]
    [InlineData("   ", BroadcastCodeFormat.Blank, "")]
    [InlineData("---", BroadcastCodeFormat.NoLetterOrDigit, "---")]
    [InlineData(" nar ", BroadcastCodeFormat.Valid, "nar")]
    public void YayinKoduBicimi_KirpilmisKodVeSonuc(string? raw, BroadcastCodeFormat expected, string code)
    {
        BroadcastCodeRules.CheckFormat(raw, out var trimmed).Should().Be(expected);
        trimmed.Should().Be(code);
    }

    [Fact]
    public void YayinKoduBicimi_UzunlukVeBarkodBicimi()
    {
        BroadcastCodeRules.CheckFormat(new string('K', 33), out _).Should().Be(BroadcastCodeFormat.TooLong);
        // Uzunluk harf/rakam denetiminden önce: ikisine de uyan kod "uzun" döner (yeni uçta code-too-long).
        BroadcastCodeRules.CheckFormat(new string('-', CatalogLimits.BroadcastCode + 1), out _).Should().Be(BroadcastCodeFormat.TooLong);
        BroadcastCodeRules.CheckFormat($" {new string('K', 32)} ", out var trimmed).Should().Be(BroadcastCodeFormat.Valid);
        trimmed.Should().HaveLength(32);
        BroadcastCodeRules.CheckFormat(BarcodeAllocator.Format(12), out _).Should().Be(BroadcastCodeFormat.ReservedBarcode);
        BroadcastCodeRules.CheckFormat("K" + BarcodeAllocator.Format(12)[1..], out _).Should().Be(BroadcastCodeFormat.Valid);
    }

    [Fact] public void BedenTekrari_IlkCiftSoldanSaga()
    {
        VariantValues.FirstDuplicate([("A", ""), ("B", ""), ("B", ""), ("A", "")]).Should().Be((0, 3));
        VariantValues.FirstDuplicate(new[] { "m", "M", " M " }.Select(v => (VariantValues.Normalize(v), "")).ToList()).Should().Be((0, 1));
        VariantValues.FirstDuplicate([("S", ""), ("M", "")]).Should().BeNull();
        (VariantValues.Trim("  "), VariantValues.Trim(" S ")).Should().Be(((string?)null, "S"));
    }

    [Fact] public async Task YeniUrunNumaralari_TekAyirmaSirayla()
    {
        await using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var licenseId = Guid.NewGuid();
        var numbers = await NewProductNumbers.AllocateAsync(new BarcodeAllocator(db), licenseId, 4, withProductBarcode: false, default);
        numbers.VariantBarcodes.Should().Equal(Enumerable.Range(1, 4).Select(n => BarcodeAllocator.Format(n)));
        numbers.ProductBarcode.Should().BeNull("ürün barkodu istenmedi");
        db.ChangeTracker.Entries<BarcodeCounter>().Should().ContainSingle().Which.Entity.Next.Should().Be(5);
        await FluentActions.Awaiting(() => NewProductNumbers.AllocateAsync(new BarcodeAllocator(db), licenseId, 0, withProductBarcode: false, default)).Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task YeniUrunNumaralari_UrunBarkoduAyirmaninSonunda()
    {
        await using var db = new LicenseDbContext(new DbContextOptionsBuilder<LicenseDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var licenseId = Guid.NewGuid();
        var numbers = await NewProductNumbers.AllocateAsync(new BarcodeAllocator(db), licenseId, 4, withProductBarcode: true, default);
        numbers.VariantBarcodes.Should().Equal(Enumerable.Range(1, 4).Select(n => BarcodeAllocator.Format(n)));
        numbers.ProductBarcode.Should().Be(BarcodeAllocator.Format(5));
        await db.SaveChangesAsync();
        (await NewProductNumbers.AllocateAsync(new BarcodeAllocator(db), licenseId, 0, withProductBarcode: true, default))
            .Should().BeEquivalentTo(new { VariantBarcodes = Array.Empty<string>(), ProductBarcode = BarcodeAllocator.Format(6) });
        await FluentActions.Awaiting(() => NewProductNumbers.AllocateAsync(new BarcodeAllocator(db), licenseId, 0, withProductBarcode: false, default))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact] public void GirisSatiri_AlanlarSabit()
    {
        var (license, product, variant, request, actor, now) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var row = StockEntryRow.Create(license, product, variant, 3, "irsaliye", request, actor, now);
        row.Id.Should().NotBeEmpty();
        row.Should().BeEquivalentTo(new { LicenseId = license, ProductId = product, ProductVariantId = (Guid?)variant, Quantity = 3,
            Reason = StockMovementReason.Entry, Note = "irsaliye", RequestId = (Guid?)request, OrderId = (Guid?)null, OccurredAt = now,
            CreatedAt = now, CreatedByOperatorId = (Guid?)actor });
    }

    [Fact] public void FotografKurali_TurVeBoyut()
    {
        new[] { ProductPhotoRules.IsAllowedType(" IMAGE/WEBP "), ProductPhotoRules.IsAllowedType("image/gif"), ProductPhotoRules.IsAllowedType(null) }
            .Should().Equal(true, false, false);
        // tr-TR'de kültürlü küçültme "I"yı noktasız "ı" yapar ("ımage/webp"): tür kültürden bağımsız okunmalı.
        var onceki = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            ProductPhotoRules.IsAllowedType(" IMAGE/WEBP ").Should().BeTrue();
        }
        finally { CultureInfo.CurrentCulture = onceki; }
        new[] { 0L, ProductPhotoRules.MaxSizeBytes, ProductPhotoRules.MaxSizeBytes + 1 }.Select(ProductPhotoRules.IsAllowedSize).Should().Equal(false, true, false);
    }
}
