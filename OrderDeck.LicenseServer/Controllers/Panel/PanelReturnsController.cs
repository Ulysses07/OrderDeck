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
    /// <summary>Not kapatmada istenen karar notun kesinleşmiş kararından farklı (409).</summary>
    public const string ExchangeConflictTitle = "exchange-already-closed";

    /// <summary>Not bu lisansta yok (404).</summary>
    public const string ExchangeNotFoundTitle = "exchange-not-found";

    private readonly LicenseDbContext _db;
    private readonly ReturnQueries _queries;
    private readonly PendingExchangeService _exchanges;

    public PanelReturnsController(LicenseDbContext db, ReturnQueries queries, PendingExchangeService exchanges)
    {
        _db = db;
        _queries = queries;
        _exchanges = exchanges;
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

    /// <summary>
    /// Açık değişim notları, <c>(CreatedAt, Id)</c> artan sırada (<see cref="ReturnQueries.PendingExchangesAsync"/>).
    /// Müşteri seçilirse asıl kayıt ve birleşmiş kopyaları taranır. İmleç <paramref name="afterAt"/> ve
    /// <paramref name="afterId"/> birlikte gelir; yarım imleç ve 1–100 dışı sayfa boyutu 400. Notları listelemek için
    /// iade yeter; stok ya da müşteri izni aranmaz.
    /// </summary>
    [HttpGet("pending-exchanges")]
    [PanelAccess(PanelSection.Returns)]
    public async Task<IActionResult> PendingExchanges(
        [FromQuery] Guid? customerId,
        [FromQuery] DateTimeOffset? afterAt,
        [FromQuery] Guid? afterId,
        [FromQuery] int take = ReturnQueries.DefaultExchangePage,
        CancellationToken ct = default)
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";

        var licenseId = await PanelLicenseScope.ResolveAsync(_db, User, ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        try
        {
            return Ok(await _queries.PendingExchangesAsync(licenseId.Value, customerId, afterAt, afterId, take, ct));
        }
        catch (InvalidReturnException e)
        {
            return Problem(title: e.Code, statusCode: 400);
        }
    }

    /// <summary>
    /// Notu "Gönderildi" (<c>Dispatched</c>) ya da "İptal" (<c>Cancelled</c>) ile kapatır
    /// (<see cref="PendingExchangeService.CloseAsync"/>). Karar ve aynı kararın tekrarı 204; not başka bir kararla
    /// kapanmışsa 409; başka durum 400; bu lisansta olmayan not 404. Kapatan eleman kaydedilir, sahipte boş kalır.
    /// Yalnız notu kapatır: satış, stok, alacak ve mesaj değişmez.
    /// </summary>
    [HttpPost("pending-exchanges/{id:guid}/close")]
    [PanelAccess(PanelSection.Returns)]
    public async Task<IActionResult> CloseExchange(Guid id, CloseExchangeRequest req, CancellationToken ct)
    {
        var licenseId = await PanelLicenseScope.ResolveAsync(_db, User, ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        try
        {
            var decided = await _exchanges.CloseAsync(licenseId.Value, id, req.Status, User.GetOperatorId(), ct);
            return decided == req.Status
                ? NoContent()
                : Problem(title: ExchangeConflictTitle, statusCode: 409);
        }
        catch (InvalidReturnException e)
        {
            return Problem(title: e.Code, statusCode: 400);
        }
        catch (KeyNotFoundException)
        {
            return Problem(title: ExchangeNotFoundTitle, statusCode: 404);
        }
    }
}
