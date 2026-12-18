using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using OrderDeck.LicenseServer.Services.Auth;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Paylaşılan ürün okumalarının görünüm kapısı (Y11). Yanıt saklanmaz: aynı adresin gövdesi görünüme ve o anki
/// izne göre değişir, eski bir görünüm önbellekten geri gelmemeli.
/// </summary>
internal static class PanelViewScope
{
    /// <summary>
    /// Görünüm kabul edildiyse null döner ve <paramref name="view"/> doludur (<see cref="PanelSection.None"/>: mevcut
    /// tam yanıt). Reddedildiyse 400 <c>invalid-view</c> veya 403 <c>section-forbidden</c> sonucu döner. İstek
    /// verisi yoksa varsayılan kapalıdır.
    /// </summary>
    public static IActionResult? Resolve(ControllerBase controller, PanelSection allowed, out PanelSection view)
    {
        controller.Response.Headers[HeaderNames.CacheControl] = "no-store";

        var access = PanelAccess.Current(controller.HttpContext);
        var status = StatusCodes.Status403Forbidden;
        view = PanelSection.None;
        if (access is not null && access.TryResolveView(controller.Request, allowed, out view, out status))
            return null;

        return status == StatusCodes.Status400BadRequest
            ? controller.Problem(title: PanelAccess.InvalidViewTitle,
                detail: "Görünüm (view) eksik, geçersiz veya birden fazla verilmiş.", statusCode: status)
            : controller.Problem(title: PanelAccessFilter.SectionForbiddenTitle,
                detail: "Bu bölüme erişim yetkin yok.", statusCode: StatusCodes.Status403Forbidden);
    }
}
