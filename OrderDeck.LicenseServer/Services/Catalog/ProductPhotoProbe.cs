using Microsoft.Extensions.Logging;
using OrderDeck.LicenseServer.Services.BroadcastPosts;

namespace OrderDeck.LicenseServer.Services.Catalog;

/// <summary>Yoklamadan geçmiş fotoğraf: anahtar istekten, tür ve boyut depodan, ölçüler istekten (§6.1.10).</summary>
public sealed record ProbedPhoto(string ObjectKey, string ContentType, long SizeBytes, int? Width, int? Height);

/// <summary>
/// Kart doğmadan yüklenen fotoğrafların kayıttan önceki depo yoklaması (tasarım §6.1.10). İşlemin dışında, ondan önce
/// çağrılır (§6.1.6): işlemin içinde ağ çağrısı yok. Tekrar oynatmada çağrılmaz. Anahtarların bu ürünün önekinde
/// olduğu saf denetimde (<see cref="ProductEntryRules"/>) zaten sınanmıştır.
/// </summary>
public static class ProductPhotoProbe
{
    /// <summary>
    /// Bundan eski nesne reddedilir: gece temizliği bağlanmamış yüklemeyi 24 saatte siliyor, bağlanmış fotoğrafın
    /// dosyası yarışta silinmesin. Tam 20 saat kabul.
    /// </summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(20);

    /// <summary>
    /// Fotoğrafları dizi sırasıyla yoklar; ilk hatada durur ve o hatayı döner. Depo istek iptali dışında herhangi bir
    /// istisna atarsa "depoya ulaşılamıyor" sayılır (günlüğe anahtar yazılmaz). Son değişiklik anı boşsa nesne taze
    /// sayılır.
    /// </summary>
    public static async Task<(IReadOnlyList<ProbedPhoto> Photos, ProductEntryRejection? Rejection)> ProbeAsync(
        IBroadcastMediaStorage storage, IReadOnlyList<CompleteProductPhoto> photos, DateTimeOffset now, ILogger log,
        CancellationToken ct)
    {
        var probed = new List<ProbedPhoto>(photos.Count);
        for (var i = 0; i < photos.Count; i++)
        {
            var photo = photos[i];
            var key = photo.ObjectKey!;
            MediaObjectInfo? info;
            try
            {
                info = await storage.HeadAsync(key, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                log.LogWarning("products/complete: fotoğraf deposu yoklanamadı ({ExceptionType})", ex.GetType().Name);
                return Rejected(ProductEntryRules.PhotoStorageUnavailable);
            }

            if (info is null) return Rejected(ProductEntryRules.PhotoMissing(i));
            if (!ProductPhotoRules.IsAllowedType(info.ContentType) || !ProductPhotoRules.IsAllowedSize(info.SizeBytes))
                return Rejected(ProductEntryRules.PhotoInvalid(i));
            if (info.LastModified is { } m && now - m > MaxAge) return Rejected(ProductEntryRules.PhotoExpired(i));

            probed.Add(new ProbedPhoto(key, info.ContentType, info.SizeBytes, photo.Width, photo.Height));
        }
        return (probed, null);
    }

    private static (IReadOnlyList<ProbedPhoto> Photos, ProductEntryRejection? Rejection) Rejected(
        ProductEntryRejection rejection) => (Array.Empty<ProbedPhoto>(), rejection);
}
