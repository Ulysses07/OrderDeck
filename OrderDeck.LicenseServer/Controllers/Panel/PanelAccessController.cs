using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using OrderDeck.LicenseServer.Services.Auth;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Oturumun kendi panel erişimi. Sahipte bağ alanları null ve dokuz anahtarın tamamı; elemanda kendi
/// lisans bağı ve yalnız kendi seçimi. Boş seçim <c>[]</c> olarak döner.
/// </summary>
public sealed record PanelAccessDto(
    bool IsOwner,
    Guid CustomerId,
    Guid? OperatorId,
    Guid? LicenseId,
    string[] Permissions);

/// <summary>
/// Panelin menü, rota ve rozetleri için bölüm listesini verir. Yanıt yalnız bu istekte doğrulamanın
/// veritabanından okuduğu <see cref="PanelAccess"/> değerinden üretilir: jeton iddiası, başlık veya hedef eleman
/// parametresi kullanılmaz, başka elemanın seçimi bu uçtan okunamaz. Seçim her istekte değişebileceği için
/// yanıt önbelleğe alınmaz.
/// </summary>
[ApiController]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
[Route("api/panel/access")]
public sealed class PanelAccessController : ControllerBase
{
    /// <summary>Doğrulamanın erişim yazmadığı (tutarsız müşteri jetonu) isteğin 403 başlığı; gövdede izin yok.</summary>
    public const string UnavailableTitle = "panel-access-unavailable";

    /// <summary>
    /// Her elemana açık ortak okuma: hiç bölümü kalmayan eleman da kendi boş seçimini okur (oturum sürer).
    /// </summary>
    [HttpGet]
    [PanelAccess(PanelAudience.AnyOperator)]
    public IActionResult Get()
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";

        // Doğrulama erişimi yazmadıysa (tutarsız jeton) sahip ya da boş liste uydurulmaz.
        var access = PanelAccess.Current(HttpContext);
        if (access is null)
            return Problem(title: UnavailableTitle, detail: "Erişim bilgisi okunamadı, yeniden giriş yapın.",
                statusCode: StatusCodes.Status403Forbidden);

        return Ok(new PanelAccessDto(
            access.IsOwner,
            access.CustomerId,
            access.OperatorId,
            access.LicenseId,
            PanelSections.Keys(access.IsOwner ? PanelSection.All : access.Sections)));
    }
}
