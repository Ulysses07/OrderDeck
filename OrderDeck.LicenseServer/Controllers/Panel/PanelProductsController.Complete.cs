using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.BroadcastPosts;
using OrderDeck.LicenseServer.Services.Catalog;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Tek ekrandan ürün girişi (tasarım §6.1): yeni kartın kaydı ve kart doğmadan fotoğraf yükleme adresi. İki eylem de
/// bu denetleyicide: yol sabit (<c>api/panel/products/complete…</c>), kayıt ucuyla aynı yerde durur. Yeni uçların
/// retleri <see cref="ProductEntryRules"/> kataloğundan, ProblemDetails biçiminde döner (§6.1.11).
/// </summary>
public sealed partial class PanelProductsController
{
    /// <summary>
    /// Kart henüz doğmadan fotoğraf için imzalı yükleme adresi (§6.1.10). Sıra: lisans, kimlik, bu lisansta kart
    /// (başka lisansa bakılmaz: kimliğin varlığı sızmasın), tür, boyut. Anahtar bugünkü önekte
    /// (<c>{licenseId:N}/products/{productId:N}/{guid:N}.img</c>); ürün silme, gece yetim temizliği ve lisans silme
    /// onu değişmeden süpürür. Veritabanına yazılmaz.
    /// </summary>
    [PanelAccess(PanelSection.Catalog)]
    [HttpPost("complete/photo-upload-url")]
    public async Task<IActionResult> CreateCompletePhotoUploadUrl(
        [FromBody] CompletePhotoUploadRequest req, CancellationToken ct)
    {
        var licenseId = await ResolveActiveLicenseAsync(ct);
        if (licenseId is null) return Reject(ProductEntryRules.NoActiveLicense);

        if (req.ProductId is not { } productId || productId == Guid.Empty)
            return Reject(ProductEntryRules.InvalidProductId);

        if (await _db.Products.AnyAsync(p => p.Id == productId && p.LicenseId == licenseId.Value, ct))
            return Reject(ProductEntryRules.ProductExists);

        if (!ProductPhotoRules.IsAllowedType(req.ContentType))
            return Problem(title: ProductPhotoRules.UnsupportedTypeTitle,
                detail: ProductPhotoRules.UnsupportedTypeDetail, statusCode: 400);
        if (!ProductPhotoRules.IsAllowedSize(req.SizeBytes ?? 0))
            return Problem(title: ProductPhotoRules.TooLargeTitle,
                detail: ProductPhotoRules.TooLargeDetail, statusCode: 400);

        var objectKey = BroadcastMediaKeys.ProductPhotoPrefix(licenseId.Value, productId)
                        + Guid.NewGuid().ToString("N") + ".img";
        var url = await _storage.CreateUploadUrlAsync(objectKey, req.ContentType!, req.SizeBytes!.Value, ct);

        return Ok(new PanelProductPhotoController.UploadUrlDto(objectKey, url));
    }

    /// <summary>
    /// Yeni uçların reddi: <c>title</c> kod, <c>detail</c> sahibin dilinde cümle; alan hatasında uzantı <c>field</c>,
    /// verilmişse uzantı <c>productId</c>.
    /// </summary>
    private ObjectResult Reject(ProductEntryRejection rejection, Guid? productId = null)
    {
        var result = Problem(title: rejection.Title, detail: rejection.Detail, statusCode: rejection.Status);
        if (rejection.Field is not null) ((ProblemDetails)result.Value!).Extensions["field"] = rejection.Field;
        if (productId is not null) ((ProblemDetails)result.Value!).Extensions["productId"] = productId.Value;
        return result;
    }
}
