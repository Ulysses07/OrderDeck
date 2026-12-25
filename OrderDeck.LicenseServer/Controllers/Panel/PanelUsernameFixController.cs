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
/// geçer. Kuralı eylemden önce genel yetki filtresi (<see cref="PanelAccessFilter"/>) uygular: onun yanıtları (403
/// <c>section-forbidden</c>, eski panelde 409 <c>panel-update-required</c>) eyleme girmediği için <c>no-store</c> taşımaz;
/// öbür panel uçlarıyla aynı, bilinçli kabul. Kapsam kiracının bütün lisanslarıdır (müşteri kartıyla aynı). T ve R ham okunur
/// (<see cref="UsernameFixSubjectReader"/>); müşteri sorguları burada değil <c>Services/CustomerSync/UsernameFix/</c>
/// altındadır (<c>PersonScopeConventionTests</c>).
///
/// <para><b>Kapatma anahtarı</b> <c>CustomerUsernameFix:Enabled</c> (<see cref="CustomerUsernameFixOptions"/>) her istekte
/// <see cref="IOptionsMonitor{TOptions}"/> ile okunur, varsayılan kapalı; kapalıyken aday arama, önizleme ve uygulama 404'tür
/// (spec §17). Takma adın Kaldır'ı anahtardan bağımsızdır (§9): geri dönüşte operatörün tek aracıdır.</para>
///
/// <para><b>Hatalar</b> ProblemDetails'tir, başlık koddur (<see cref="UsernameFixReasons"/>). 404 kodsuzdur: anahtar kapalı,
/// Id GUID değil, başka kiracının ya da sunucuda projeksiyonu yok; "sunucuda yok" ile "başka kiracının" ayırt edilmez. 409
/// <c>different-license</c>: T ile R kiracının farklı lisanslarında. 409 <c>already-merged-elsewhere</c>: T zaten kopya;
/// <see cref="CanonicalIdExtension"/> uzantısı (gövdenin üst düzey alanı) T'nin güncel asıl kaydıdır, "N" hex. İki uçta sıra
/// aynıdır: özne okuması (404, <c>different-license</c>) kopya denetiminden önce gelir. Ön koşul retleri önizlemede 409
/// değildir: önizleme 200 döner, <c>eligible</c> false ve <c>reasons</c> doludur; uygulamada aynı kodlar 409
/// <c>not-eligible</c> ve <see cref="ReasonsExtension"/> uzantısıdır. Eylemin yanıtları, 404 ve 409 dahil, <c>no-store</c>'dur
/// (yetki filtresinin 403 ve 409'u ile çerçevenin biçim 400'ü hariç; yukarıda ve <see cref="Apply"/> özetinde).</para>
/// </summary>
[ApiController]
[Route("api/panel/customers")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelUsernameFixController : ControllerBase
{
    /// <summary>409 <c>already-merged-elsewhere</c> gövdesinde T'nin güncel asıl kaydı ("N" hex).</summary>
    public const string CanonicalIdExtension = "canonicalId";

    /// <summary>409 <c>not-eligible</c> gövdesinde ret kodları (spec §6 tablosunun sırasıyla).</summary>
    public const string ReasonsExtension = "reasons";

    private readonly UsernameFixSubjectReader _subjects;
    private readonly UsernameFixCandidateReader _candidates;
    private readonly UsernameFixPreviewService _previews;
    private readonly UsernameFixService _fixes;
    private readonly CustomerIdResolver _customerIds;
    private readonly IOptionsMonitor<CustomerUsernameFixOptions> _options;

    public PanelUsernameFixController(
        UsernameFixSubjectReader subjects, UsernameFixCandidateReader candidates, UsernameFixPreviewService previews,
        UsernameFixService fixes, CustomerIdResolver customerIds, IOptionsMonitor<CustomerUsernameFixOptions> options)
    {
        _subjects = subjects;
        _candidates = candidates;
        _previews = previews;
        _fixes = fixes;
        _customerIds = customerIds;
        _options = options;
    }

    /// <summary>
    /// T'nin gerçek hesap adayları (spec §16-1, S1; kural <see cref="UsernameFixCandidateReader"/>'da): kullanıcı adı, ad ya da
    /// telefonla arama, boş terimde T'nin aynı platformdaki grup üyeleri; en çok 20 satır. 200 gövdesi
    /// <see cref="UsernameFixCandidatesDto"/>. 404 kodsuzdur: anahtar kapalı, T'nin Id'si GUID değil, kiracının değil ya da
    /// projeksiyonu yok. T kopya ya da silinmişse 404 değil, boş listedir. Hiçbir şey yazmaz.
    /// </summary>
    /// <param name="wrongId">T: kartın hesabı ya da gruplu kartta "Bağlı hesaplar"da seçilen hesap.</param>
    /// <param name="q">Aranan metin: kırpılır, baştaki <c>@</c> atılır; boşsa grup üyeleri, iki aranabilir karakteri (izin
    /// listesindeki harf ve rakamlar, <c>_</c>, <c>.</c>; <see cref="UsernameFixCandidateReader"/>) yoksa boş liste.</param>
    /// <param name="ct">İptal.</param>
    [HttpGet("{wrongId}/username-fix/candidates")]
    [PanelAccess(PanelSection.Customers)]
    public async Task<IActionResult> Candidates(string wrongId, [FromQuery] string? q, CancellationToken ct)
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";

        if (!_options.CurrentValue.Enabled || !Guid.TryParse(wrongId, out var wrong)) return NotFound();

        var found = await _candidates.SearchAsync(User.GetTenantCustomerId(), wrong, q, ct);
        return found is null ? NotFound() : Ok(found);
    }

    /// <summary>
    /// T → R önizlemesi (spec §16-2; <see cref="UsernameFixPreviewDto"/>). Özne kilitsiz okunur: T ya da R bilinmiyorsa 404,
    /// farklı lisanstaysa 409 <c>different-license</c>; ancak ondan sonra, T kopyaysa 409 <c>already-merged-elsewhere</c>
    /// (<c>canonicalId</c> seçilen hesapsa panel "zaten yapılmış" der). Ret kodu varken gövde yine tamdır. Hiçbir şey yazmaz;
    /// uygulama ucu aynı denetimi kilit altında yeniden yapar.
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

    /// <summary>
    /// T → R uygulaması (spec §16-3; sıra <see cref="UsernameFixService"/>'te). 200 gövdesi <see cref="UsernameFixResult"/>:
    /// istekteki <c>requestId</c>, düzeltmeden sonra açılacak kart (<c>canonicalId</c>) ve <c>aliasId</c>; aynı istek ya da
    /// zaten yapılmış düzeltme ilk sonucu alır. Hatalar: 404 (anahtar kapalı, T ya da R GUID değil, bilinmiyor ya da başka
    /// kiracının); 400 <c>invalid-request</c> (<c>requestId</c> yok ya da sıfır GUID, sürüm belirteci bozuk, çakışan
    /// birimin seçimi eksik ya da geçersiz); 409 <c>busy</c> (müşteri ya da kargo kilidi zaman aşımı), <c>stale</c>
    /// (önizlemeden sonra değişen satır ya da üye kümesi; sipariş ya da kargo dosyası jetonunun çakışması, R'nin arada açılan
    /// bakiye satırı, kilitlenme kurbanı), <c>not-eligible</c>
    /// (+ <see cref="ReasonsExtension"/>; takma ad indeksinin ihlali <c>alias-exists</c>), <c>different-license</c>,
    /// <c>already-merged-elsewhere</c> (+ <see cref="CanonicalIdExtension"/>). 409'larda, ilişkisel sağlayıcıda, hiçbir şey
    /// yazılmaz (InMemory'de işlem de atomik kayıt da yoktur: çakışmadan önce yazılanlar kalır;
    /// <see cref="UsernameFixService"/> özeti, 7. madde).
    /// <para><b>Gövdenin biçim hataları</b> (bozuk JSON; <c>requestId</c> boş dize ya da GUID olmayan metin) eyleme hiç girmez:
    /// çerçevenin otomatik 400'üdür (<c>[ApiController]</c>, doğrulama ProblemDetails'i; başlık <c>invalid-request</c> değil,
    /// <c>no-store</c> yok) ve kapatma anahtarından önce gelir, anahtar kapalıyken de 400'dür. Bilinçli: yukarıdaki sıra iyi
    /// biçimli gövdeler içindir (öbür panel POST uçlarıyla aynı); panel her zaman iyi biçimli gövde gönderir ve bilinmeyen 400'ü
    /// genel metne çevirir.</para>
    /// </summary>
    /// <param name="wrongId">T: kartın hesabı ya da gruplu kartta "Bağlı hesaplar"da seçilen hesap.</param>
    /// <param name="request">Gövde: önizlemenin sürüm belirteçleri ve çakışma seçimleri.</param>
    /// <param name="ct">İptal.</param>
    [HttpPost("{wrongId}/username-fixes")]
    [PanelAccess(PanelSection.Customers)]
    public async Task<IActionResult> Apply(string wrongId, UsernameFixRequest request, CancellationToken ct)
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";

        if (!_options.CurrentValue.Enabled || !Guid.TryParse(wrongId, out var wrong)) return NotFound();

        var outcome = await _fixes.ApplyAsync(Actor(), wrong, request, ct);
        return outcome switch
        {
            { Result: { } result } => Ok(result),
            { Error: UsernameFixReasons.NotFound } => NotFound(),
            { Error: UsernameFixReasons.InvalidRequest } =>
                Problem(title: UsernameFixReasons.InvalidRequest, statusCode: StatusCodes.Status400BadRequest),
            { Error: UsernameFixReasons.NotEligible } => NotEligible(outcome.Reasons ?? []),
            { Error: UsernameFixReasons.AlreadyMergedElsewhere, CanonicalId: { } canonical } =>
                AlreadyMergedElsewhere(canonical),
            { Error: UsernameFixReasons.Busy or UsernameFixReasons.Stale or UsernameFixReasons.DifferentLicense } =>
                Problem(title: outcome.Error, statusCode: StatusCodes.Status409Conflict),
            _ => throw new InvalidOperationException($"Bilinmeyen yazım düzeltme sonucu: {outcome.Error}"),
        };
    }

    /// <summary>
    /// Takma adın "Kaldır"ı (spec §16-4, S4, S5 kural 7; kural <see cref="UsernameFixService.RemoveAliasAsync"/>'te): bundan
    /// sonra eski yazımla gelen yeni kaynaklar (form, senkron itişi, Shopper) hedefe bağlanmaz; yapılmış birleştirme, düzeltme
    /// kaydının gönderim listesindeki formlar ve kimlik kuralı kalır. 204; zaten kaldırılmışsa yine 204 (ikinci denetim satırı
    /// yok). Kapatma anahtarından bağımsızdır. 404 kodsuzdur: Id'lerden biri GUID değil, rotadaki hesap kiracının değil,
    /// takma ad yok, başka lisansta ya da güncel hedefi rotadaki kişinin üyesi değil. 409 <c>busy</c>: yazımın anahtar kilidi
    /// süresinde alınamadı (aynı yazımda bir düzeltme ya da form alınışı sürüyor); hiçbir şey yazılmaz, yeniden denemek
    /// güvenlidir.
    /// </summary>
    /// <param name="customerId">Kartın hesabı: kartı açan herhangi bir hesap (asıl kayıt, kopya ya da grup üyesi).</param>
    /// <param name="aliasId">Kart alanındaki takma adın Id'si.</param>
    /// <param name="ct">İptal.</param>
    [HttpDelete("{customerId}/username-aliases/{aliasId}")]
    [PanelAccess(PanelSection.Customers)]
    public async Task<IActionResult> RemoveAlias(string customerId, string aliasId, CancellationToken ct)
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";

        if (!Guid.TryParse(aliasId, out var alias)) return NotFound();
        return await _fixes.RemoveAliasAsync(Actor(), customerId, alias, ct) switch
        {
            UsernameAliasRemoval.Removed => NoContent(),
            UsernameAliasRemoval.NotFound => NotFound(),
            UsernameAliasRemoval.Busy =>
                Problem(title: UsernameFixReasons.Busy, statusCode: StatusCodes.Status409Conflict),
            var unknown => throw new InvalidOperationException($"Bilinmeyen takma ad kaldırma sonucu: {unknown}"),
        };
    }

    /// <summary>Denetim satırının e-posta sütununun boyu (<c>AuditLogEntry.AdminUsername</c>, nvarchar(64)); e-posta 256
    /// karaktere dek olabilir.</summary>
    private const int AuditEmailMaxLength = 64;

    /// <summary>İşlemi yapan (denetim): kiracı, işlemi yapanın e-postası (<see cref="AuditEmail"/>), eleman (sahipte boş) ve
    /// istemci adresi.</summary>
    private UsernameFixActor Actor() => new(
        User.GetTenantCustomerId(), AuditEmail(), User.GetOperatorId(), HttpContext.Connection.RemoteIpAddress?.ToString());

    /// <summary>
    /// Jetonun e-posta talebi: sahipte kiracının, elemanda elemanın. Bearer şeması gelen talepleri eşler (MapInboundClaims
    /// varsayılan açık): jetondaki <c>email</c> <see cref="System.Security.Claims.ClaimTypes.Email"/> olur; eşlenmemiş ad
    /// yedektir. Yoksa <c>(unknown)</c>. Denetim sütununun boyuna kırpılır: denetim satırının kaydı düzeltmenin ikinci kaydıdır,
    /// uzun değer bütün düzeltmeyi düşürürdü.
    /// </summary>
    private string AuditEmail()
    {
        var email = (User.FindFirst(System.Security.Claims.ClaimTypes.Email) ?? User.FindFirst("email"))?.Value;
        if (string.IsNullOrEmpty(email)) return "(unknown)";
        return email.Length <= AuditEmailMaxLength ? email : email[..AuditEmailMaxLength];
    }

    /// <summary>409 <c>already-merged-elsewhere</c>, <see cref="CanonicalIdExtension"/> uzantısıyla.</summary>
    private ObjectResult AlreadyMergedElsewhere(Guid canonicalId)
    {
        var conflict = Problem(title: UsernameFixReasons.AlreadyMergedElsewhere, statusCode: StatusCodes.Status409Conflict);
        ((ProblemDetails)conflict.Value!).Extensions[CanonicalIdExtension] = canonicalId.ToString("N");
        return conflict;
    }

    /// <summary>409 <c>not-eligible</c>, <see cref="ReasonsExtension"/> uzantısıyla.</summary>
    private ObjectResult NotEligible(IReadOnlyList<string> reasons)
    {
        var conflict = Problem(title: UsernameFixReasons.NotEligible, statusCode: StatusCodes.Status409Conflict);
        ((ProblemDetails)conflict.Value!).Extensions[ReasonsExtension] = reasons;
        return conflict;
    }
}
