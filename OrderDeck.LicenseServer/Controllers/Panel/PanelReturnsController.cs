using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Returns;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// İade geldi ekranının uçları (iade planı G22–G29). Her eylem metodunda tek kural taşır: yalnız
/// <see cref="PanelSection.Returns"/>; sahip her zaman geçer. <see cref="PanelAccessFilter"/> bu kuralı model bağlamadan
/// ve iş sorgusundan önce, her istekte veritabanından okunan güncel seçimle denetler. İzin istemciden veya önceki
/// oturumdan çıkarılmaz; <c>orders</c>, <c>customers</c> ya da <c>catalog</c> izni aranmaz.
///
/// <para>Kapsam izin denetiminden sonra çözülen tek lisanstır (<c>PanelLicenseScope.ResolveAsync</c>):
/// sahipte ilk etkin lisans, elemanda yalnız bu istekte doğrulanan bağlı lisans. Eleman sahibin lisansına düşmez;
/// lisans yoksa <c>no-active-license</c>.</para>
/// </summary>
[ApiController]
[Route("api/panel/returns")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelReturnsController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly ReturnQueries _queries;

    public PanelReturnsController(LicenseDbContext db, ReturnQueries queries)
    {
        _db = db;
        _queries = queries;
    }

    /// <summary>
    /// Ad, kullanıcı adı veya telefonla iade müşterisini bulur (<see cref="ReturnQueries.SearchCustomersAsync"/>).
    /// Arama gövdede gelir; iki karakterden kısası boş liste döner. Yanıt telefon, ödeme ve bakiye taşımaz.
    /// </summary>
    [HttpPost("search")]
    [PanelAccess(PanelSection.Returns)]
    public async Task<IActionResult> Search(ReturnSearchRequest req, CancellationToken ct)
    {
        var licenseId = await PanelLicenseScope.ResolveAsync(_db, User, ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        return Ok(await _queries.SearchCustomersAsync(licenseId.Value, req.Query, ct));
    }

    /// <summary>
    /// Müşterinin iade edilebilir satırları, lisansın dönüş ücreti ve ayar sürümü (<see cref="ReturnQueries.OptionsAsync"/>).
    /// Kimlik tireli ya da tiresiz gelebilir, birleşmiş kopyanınki de olabilir; asıl kayda çözülür. Yalnız iade ister:
    /// yanıt iade için gereken seçenekleri taşır. Satır ve ayar sürümleri kayıtta geri gönderildiği için önbelleğe alınmaz.
    /// </summary>
    [HttpGet("customers/{id:guid}/orders")]
    [PanelAccess(PanelSection.Returns)]
    public async Task<IActionResult> Orders(Guid id, CancellationToken ct)
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";

        var licenseId = await PanelLicenseScope.ResolveAsync(_db, User, ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        return Ok(await _queries.OptionsAsync(licenseId.Value, id, ct));
    }
}
