using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Panelden "Yanlış yazılmış adı düzelt" (spec 2026-12-22 §6, §15, §16): kullanıcı adı yanlış yazılmış müşteri satırı (T)
/// gerçek hesabın (R) kopyası yapılır. Her eylem tek kural taşır: <see cref="PanelSection.Customers"/> (S2); sahip her zaman
/// geçer. Kapsam kiracının bütün lisanslarıdır (müşteri kartıyla aynı). T ve R ham okunur
/// (<see cref="UsernameFixSubjectReader"/>); müşteri sorguları burada değil <c>Services/CustomerSync/UsernameFix/</c>
/// altındadır (<c>PersonScopeConventionTests</c>).
///
/// <para><b>Kapatma anahtarı</b> <c>CustomerUsernameFix:Enabled</c> (<see cref="CustomerUsernameFixOptions"/>) her istekte
/// <see cref="IOptionsMonitor{TOptions}"/> ile okunur, varsayılan kapalı; kapalıyken önizleme 404'tür (spec §17).</para>
///
/// <para><b>Hatalar</b> ProblemDetails'tir, başlık koddur (<see cref="UsernameFixReasons"/>). 404 kodsuzdur: anahtar kapalı,
/// Id GUID değil, başka kiracının ya da sunucuda projeksiyonu yok; "sunucuda yok" ile "başka kiracının" ayırt edilmez. 409
/// <c>different-license</c>: T ile R kiracının farklı lisanslarında. 409 <c>already-merged-elsewhere</c>: T zaten kopya;
/// <c>canonicalId</c> uzantısı (gövdenin üst düzey alanı) T'nin güncel asıl kaydıdır, "N" hex. Ön koşul retleri 409 değildir:
/// önizleme 200 döner, <c>eligible</c> false ve <c>reasons</c> doludur. Okumalar <c>no-store</c>'dur.</para>
/// </summary>
[ApiController]
[Route("api/panel/customers")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelUsernameFixController : ControllerBase
{
    /// <summary>409 <c>already-merged-elsewhere</c> gövdesinde T'nin güncel asıl kaydı ("N" hex).</summary>
    public const string CanonicalIdExtension = "canonicalId";

    private readonly UsernameFixSubjectReader _subjects;
    private readonly UsernameFixPreviewService _previews;
    private readonly CustomerIdResolver _customerIds;
    private readonly IOptionsMonitor<CustomerUsernameFixOptions> _options;

    public PanelUsernameFixController(
        UsernameFixSubjectReader subjects, UsernameFixPreviewService previews, CustomerIdResolver customerIds,
        IOptionsMonitor<CustomerUsernameFixOptions> options)
    {
        _subjects = subjects;
        _previews = previews;
        _customerIds = customerIds;
        _options = options;
    }

    /// <summary>
    /// T → R önizlemesi (spec §16-2; <see cref="UsernameFixPreviewDto"/>). Özne kilitsiz okunur; T kopyaysa hedef ne olursa
    /// olsun 409 <c>already-merged-elsewhere</c> (<c>canonicalId</c> seçilen hesapsa panel "zaten yapılmış" der). Ret kodu
    /// varken gövde yine tamdır. Hiçbir şey yazmaz; uygulama ucu aynı denetimi kilit altında yeniden yapar.
    /// </summary>
    /// <param name="wrongId">T: kartın hesabı ya da gruplu kartta "Bağlı hesaplar"da seçilen hesap.</param>
    /// <param name="into">R: aramada seçilen hesap.</param>
    /// <param name="ct">İptal.</param>
    [HttpGet("{wrongId}/username-fix")]
    [PanelAccess(PanelSection.Customers)]
    public async Task<IActionResult> Preview(string wrongId, [FromQuery] string? into, CancellationToken ct)
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";

        if (!_options.CurrentValue.Enabled
            || !Guid.TryParse(wrongId, out var wrong) || !Guid.TryParse(into, out var real))
            return NotFound();

        var read = await _subjects.ReadAsync(User.GetTenantCustomerId(), wrong, real, hold: false, ct);
        if (read is UsernameFixSubjectResult.DifferentLicense)
            return Problem(title: UsernameFixReasons.DifferentLicense, statusCode: StatusCodes.Status409Conflict);
        if (read is not UsernameFixSubjectResult.Found { Subject: var subject }) return NotFound();

        if (subject.Wrong.MergedIntoId is not null)
            return AlreadyMergedElsewhere(await _customerIds.CanonicalOfAsync(subject.LicenseId, subject.Wrong.Id, ct));

        return Ok(await _previews.BuildAsync(subject, DateTimeOffset.UtcNow, ct));
    }

    /// <summary>409 <c>already-merged-elsewhere</c>, <see cref="CanonicalIdExtension"/> uzantısıyla.</summary>
    private ObjectResult AlreadyMergedElsewhere(Guid canonicalId)
    {
        var conflict = Problem(title: UsernameFixReasons.AlreadyMergedElsewhere, statusCode: StatusCodes.Status409Conflict);
        ((ProblemDetails)conflict.Value!).Extensions[CanonicalIdExtension] = canonicalId.ToString("N");
        return conflict;
    }
}
