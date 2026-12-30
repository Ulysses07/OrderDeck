using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.LicenseServer.Services.Catalog;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Catalog;

/// <summary>
/// Kart doğmadan yüklenen fotoğrafın kayıttan önceki depo yoklaması (tasarım §6.1.10): tür ve boyut depodan,
/// ilk hata dizi sırasıyla, 20 saatten eski nesne ve ulaşılamayan depo ayrı ret.
/// </summary>
public class ProductPhotoProbeTests
{
    private static readonly DateTimeOffset Simdi = DateTimeOffset.UtcNow;
    private readonly FakeBroadcastMediaStorage _media = new();
    private string Yukle(string type = "image/webp", long size = 2048, double saatOnce = 1)
    {
        var key = $"{Guid.NewGuid():N}/products/{Guid.NewGuid():N}/{Guid.NewGuid():N}.img";
        _media.Seed(key, size, type, Simdi.AddHours(-saatOnce));
        return key;
    }
    private Task<(IReadOnlyList<ProbedPhoto> Photos, ProductEntryRejection? Rejection)> Yokla(params string[] keys) =>
        ProductPhotoProbe.ProbeAsync(_media, keys.Select((k, i) => new CompleteProductPhoto(k, 800 + i, 600)).ToList(), Simdi, NullLogger.Instance, default);

    [Fact]
    public async Task Yoklama_SiraylaTurVeBoyutDepodan()
    {
        var (k1, k2) = (Yukle("image/webp", 2048), Yukle("image/jpeg", 1024, saatOnce: 19));
        var (photos, rejection) = await Yokla(k1, k2);
        rejection.Should().BeNull();
        photos.Should().Equal(new ProbedPhoto(k1, "image/webp", 2048, 800, 600), new ProbedPhoto(k2, "image/jpeg", 1024, 801, 600));
    }

    [Fact]
    public async Task Yoklama_IlkHataSiraylaDoner()
    {
        var ok = Yukle();
        (await Yokla(ok, $"{Guid.NewGuid():N}.img")).Rejection.Should().Be(ProductEntryRules.PhotoMissing(1));
        foreach (var bad in new[] { Yukle("image/gif"), Yukle(size: ProductPhotoRules.MaxSizeBytes + 1), Yukle(size: 0) })
            (await Yokla(ok, bad)).Rejection.Should().Be(ProductEntryRules.PhotoInvalid(1));
        (await Yokla(ok, Yukle(saatOnce: 21))).Rejection.Should().Be(ProductEntryRules.PhotoExpired(1));
        var down = Yukle();
        _media.UnreachableKeys[down] = 0;
        (await Yokla(down, $"{Guid.NewGuid():N}.img")).Rejection.Should().Be(ProductEntryRules.PhotoStorageUnavailable);
    }

    [Fact]
    public async Task Depo_HeadSonDegisiklikAniniTasir()
    {
        var key = Yukle(saatOnce: 3);
        (await _media.HeadAsync(key))!.LastModified.Should().Be(Simdi.AddHours(-3));
    }
}
