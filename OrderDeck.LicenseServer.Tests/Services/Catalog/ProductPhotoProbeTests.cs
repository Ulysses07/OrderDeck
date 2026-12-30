using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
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

    [Fact]
    public async Task Yas_Tam20SaatKabul_BirTikEskisiRet()
    {
        (await Yokla(Yukle(saatOnce: 20))).Rejection.Should().BeNull();
        var key = $"{Guid.NewGuid():N}/products/{Guid.NewGuid():N}/{Guid.NewGuid():N}.img";
        _media.Seed(key, 2048, "image/webp", Simdi - ProductPhotoProbe.MaxAge - TimeSpan.FromTicks(1));
        (await Yokla(key)).Rejection.Should().Be(ProductEntryRules.PhotoExpired(0));
    }

    [Fact]
    public async Task DamgasizNesneTaze_IstekIptaliYenidenFirlar()
    {
        var depo = new DamgasizDepo();
        CompleteProductPhoto[] photos = [new($"{Guid.NewGuid():N}.img", null, null)];
        var (probed, rejection) = await ProductPhotoProbe.ProbeAsync(depo, photos, Simdi, NullLogger.Instance, default);
        (rejection, probed.Count).Should().Be(((ProductEntryRejection?)null, 1));
        await FluentActions.Awaiting(() => ProductPhotoProbe.ProbeAsync(depo, photos, Simdi, NullLogger.Instance, new CancellationToken(canceled: true)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>Son değişiklik anı bildirmeyen depo; HEAD istek iptalini dinler. Yalnız <c>HeadAsync</c> çağrılır.</summary>
    private sealed class DamgasizDepo : IBroadcastMediaStorage
    {
        public Task<MediaObjectInfo?> HeadAsync(string objectKey, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<MediaObjectInfo?>(new MediaObjectInfo(1024, "image/png"));
        }

        public Task<string> CreateUploadUrlAsync(string objectKey, string contentType, long sizeBytes, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string> CreateDownloadUrlAsync(string objectKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task DeleteAsync(string objectKey, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<MediaObjectListing>> ListAsync(string prefix, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<MediaDeleteFailure>> DeleteObjectsAsync(IReadOnlyList<string> keys, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
