using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Sms;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Her kampanya SMS'ine basılan gönderici kimliği beyanı (tacir: MERSİS; esnaf: ad soyad + VKN/TCKN; ikisinde de
/// iletişim telefonu).
///
/// <para><b>Owner-only.</b> Beyan yayıncının yasal kimliği ve TCKN taşıyabilir; staff operatör ne görür ne
/// değiştirir.</para>
/// </summary>
[ApiController]
[Route("api/panel/netgsm/account/sender-identity")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelSmsSenderIdentityController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly SmsSenderIdentityService _identities;

    public PanelSmsSenderIdentityController(LicenseDbContext db, SmsSenderIdentityService identities)
    {
        _db = db;
        _identities = identities;
    }

    public sealed record SaveRequest(
        string? Kind, string? MersisNo, string? FullName, string? TaxNumber, string? ContactPhone);

    private IActionResult? OwnerOnly() =>
        User.IsOperator()
            ? Problem(title: "owner-only",
                detail: "Gönderici kimliğini yalnız hesap sahibi görüntüleyip değiştirebilir.",
                statusCode: 403)
            : null;

    [HttpGet]
    [PanelAccess(PanelAudience.OwnerOnly)]
    public async Task<IActionResult> GetAsync(CancellationToken ct)
    {
        if (OwnerOnly() is { } forbidden) return forbidden;

        var licenseId = await PanelLicenseScope.ResolveAsync(_db, User.GetTenantCustomerId(), ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        return Ok(await _identities.GetViewAsync(licenseId.Value, ct));
    }

    [HttpPut]
    [PanelAccess(PanelAudience.OwnerOnly)]
    public async Task<IActionResult> SaveAsync([FromBody] SaveRequest req, CancellationToken ct)
    {
        if (OwnerOnly() is { } forbidden) return forbidden;

        var licenseId = await PanelLicenseScope.ResolveAsync(_db, User.GetTenantCustomerId(), ct);
        if (licenseId is null) return Problem(title: "no-active-license", statusCode: 400);

        var error = SmsSenderIdentityRules.Validate(
            new SenderIdentityInput(req.Kind, req.MersisNo, req.FullName, req.TaxNumber, req.ContactPhone),
            out var values);
        if (error is not null)
            return Problem(title: "invalid-sender-identity", detail: error, statusCode: 400);

        var view = await _identities.UpsertAsync(licenseId.Value, values!, ct);
        return view is null
            ? Problem(title: "netgsm-account-missing",
                detail: "Gönderici kimliğinden önce Netgsm kurulumunun kaydedilmesi gerekir.",
                statusCode: 409)
            : Ok(view);
    }
}
