using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Shipping;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Kargo adımı uçları (banka havalesi spec'i 2026-10-10 §6 <c>shipping-steps</c>, §2.7, §4.6.2, §4.6.3; S3d planı Görev 10, 11, Karar
/// 10, 22, 24). §6'nın üç ucu bu denetleyicidedir: liste, sipariş seçme kartının aday ucu ve masaüstünün kararı. Panel yalnız listeyi
/// okur; B-W1'in "Kargo kararı bekleyenler" kartı üçünü de çağırır (Bearer-Customer, panel ve WPF aynı uçlar).
/// <list type="bullet">
///   <item><c>GET ?state=pending</c> — bekleyen adımlar (§4.6.3; sayaç ve kartla tek ifade), <c>StateChangedAt</c> sırasıyla, en çok
///   <see cref="ShippingStepReader.MaxItems"/>, sayfasız (<see cref="ShippingStepListDto"/>). <c>state</c> yalnız <c>pending</c>
///   (kenar boşluğu ve büyük-küçük harf önemsenmez); yoksa ya da başkaysa 400 <c>invalid-state</c>. Banka lisansı yoksa boş liste.
///   Öğe §6'nın beş alanını (müşteri, tutar, neden, dosyanın tutarı ve sürümü, sipariş sayısı) ve B-W1 çekmecelerinin girdilerini
///   (<c>debt</c>, <c>pool</c>, <c>live</c>, <c>selectable</c>, <c>allowedDecisions</c>) taşır; kurallar
///   <see cref="ShippingStepReader"/>'da.</item>
///   <item><c>GET {stepId}/candidates</c> — seçimli nedenli (<c>OrderSetUnknown</c>, <c>OrdersChanged</c>, <c>NothingToBind</c>)
///   <c>NeedsDecision</c> adımda kişinin bağsız siparişleri yayına göre, ön işaret, yeterlilik ve işaretsiz bilgiyle
///   (<see cref="ShippingCandidatesDto"/>; kurallar <see cref="ShippingStepCandidates"/> ve <see cref="ShippingPreMark"/>'ta). Banka
///   lisansı yoksa ya da adım onun değilse 404; satış senkronu kapalıysa 409 <c>mode-off</c>; adım seçimli nedenli
///   <c>NeedsDecision</c> değilse (seçimsiz neden, <c>BoundNeedsDecision</c>, <c>Waiting</c>, <c>Reverting</c>, kapanmış) 409
///   <c>stale</c>; aday sayısı <c>SalesCommandService.MaxSetOrders</c>'ı aşarsa 409 <c>too-many-candidates</c>.</item>
///   <item><c>POST {stepId}/decide {decision, stepVersion, shipmentVersion?, requestId, orderIds?[{id, version}]}</c> — kümeyi bağlar
///   ve kararı aynı işlemde uygular (<see cref="ShippingDecideResultDto"/>; kurallar <see cref="ShippingStepDecisionService"/>'te). Sıra:
///   gövde (eksik <c>decision</c>, <c>stepVersion</c> ya da <c>requestId</c>, boş <c>requestId</c>, Id'siz ya da sürümsüz sipariş 400
///   <c>invalid-request</c>; bilinmeyen karar 400 <c>invalid-decision</c>), banka lisansı (yoksa 404), servis: adım bu lisansta yoksa
///   404; aynı <c>requestId</c> 200 ve ilk yanıt; nedene uymayan karar 400 <c>invalid-decision</c>, seçimli nedende <c>orderIds</c>
///   yoksa, yinelenen Id ya da aday tavanı 400 <c>invalid-request</c>, seçimsiz nedende <c>orderIds</c> 400 <c>orders-not-allowed</c>;
///   409 <c>stale</c> ("Bilgi değişti; listeyi yenileyin."), <c>mode-off</c> ("Satış senkronu kapalı; 'Elle gir' kullanın.") ve
///   <c>sibling-pending</c> ("Siparişlerin bir kısmı henüz kargo dosyasına bağlanmadı; birazdan yeniden deneyin."; <c>Shortage</c>
///   kararının sonucu aynı ödemenin kardeş adımlarının bağlanmasına ya da geri alınan bir adımın bağ devrine bağlı (kontrolcü kararı 11:
///   devirde bağ vardır, devredilmektedir) ve karar saklanamıyor: bağlı adımda, bağsız adımda da kümenin
///   kalanı yoksa; kontrolcü kararı 6 inceltmesi ve 10, Karar 22'nin kod listesinden bilinçli sapma; B-W1 onu bağlı ve bağsız kartta
///   tanımalı, bugün istemci yok). "Zaten kargolandı" 200 + <c>shipped: true</c>. Seçimsiz nedende dosya kapanmışken (kargolanmış ya
///   da alıcı ödemeli) kalan bağlandıysa yanıtın <c>shipmentId</c>'si kararın indiği kalanın dosyasıdır, listedeki dosyadan farklıdır
///   (kontrolcü kararı 7, 10). Aktör <see cref="BankActor.From"/>'dan (personel, sahip, WPF).</item>
/// </list>
/// <para><b>Üç hâl (§2.7).</b> Kargo adımı uçları verilmiş kararı düzeltir: üç hâlde de açıktır (<c>enabled</c>, <c>stopped</c>,
/// <c>off</c>); soruların hâl kapısı yoktur. Kill switch onları da kapatsaydı takılı kargo adımı kapatılamazdı.</para>
/// <para><b>Panel lisansı (S3a Karar 16).</b> Uçlar kiracının panel lisansınındır (<see cref="BankTransferReader.BankLicenseAsync"/>,
/// havale uçlarıyla aynı tanım): çok lisanslı kiracıda adımın başka lisansta olması 404'tür.</para>
/// <para><b>Veri.</b> Ad (FullName), görünen ad ve mesaj metni ayrı alan olarak hiçbir uçta dönmez; müşterinin tanıtıcısı (telde
/// <c>username</c>) yalnız listenin müşterisinde (silinmiş müşteride boş), aday ucunda dönmez (§6). Tanıtıcı gösterilen handle'dır
/// (<see cref="BankCustomerRef.Username"/>): YouTube kanal kimlikli müşteride görünen adı, o boşsa ad soyadı taşır. Okuma denetimi
/// yazılmaz: hareket metni ve IBAN dönmez (S3a Karar 18 emsali).</para>
/// <para><b>Yetki (Y08).</b> Liste <c>payments</c> ister; aday ve karar yalnız sahibindir (masaüstünden gelir, aday yanıtı sipariş,
/// fiyat ve yayın bilgisi taşır): her eleman 403 <c>owner-only</c> alır, bağlamadan ve banka başlığından önce
/// (<see cref="PanelAccessFilter"/>).</para>
/// <para>Prod'da canlı ve verisiz: karar katmanı uyurken adım doğmaz, liste boş, aday ucu ve karar 404.</para>
/// </summary>
[ApiController]
[Route("api/panel/bank-transfers/shipping-steps")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
[TypeFilter(typeof(PanelBankLicenseScopeFilter))]
public sealed class PanelShippingStepsController(
    BankTransferReader reader,
    ShippingStepReader steps,
    ShippingStepCandidates candidates,
    ShippingStepDecisionService decisions) : ControllerBase
{
    /// <summary>Bekleyen kargo adımları (sınıf özeti).</summary>
    /// <param name="state">Yalnız <c>pending</c>.</param>
    /// <param name="ct">İptal.</param>
    [HttpGet]
    [PanelAccess(PanelSection.Payments)]
    public async Task<IActionResult> List([FromQuery] string? state, CancellationToken ct)
    {
        if (state?.Trim().ToLowerInvariant() != ShippingStepReader.PendingState)
            return Problem(title: "invalid-state", detail: "Liste yalnız pending olabilir.",
                statusCode: StatusCodes.Status400BadRequest);

        var license = await PanelBankLicenseScopeFilter.ResolveAsync(HttpContext, reader, ct);
        if (license is not { } licenseId) return Ok(new ShippingStepListDto([]));
        return Ok(await steps.ListAsync(licenseId, DateTimeOffset.UtcNow, ct, Request.Headers.UserAgent.ToString()));
    }

    /// <summary>Sipariş seçme kartının adayları (sınıf özeti).</summary>
    /// <param name="stepId">Kargo adımı.</param>
    /// <param name="ct">İptal.</param>
    [HttpGet("{stepId:guid}/candidates")]
    [PanelAccess(PanelAudience.OwnerOnly)]
    public async Task<IActionResult> Candidates(Guid stepId, CancellationToken ct)
    {
        var license = await PanelBankLicenseScopeFilter.ResolveAsync(HttpContext, reader, ct);
        if (license is not { } licenseId) return NotFound();

        var result = await candidates.ReadAsync(licenseId, stepId, ct);
        return result.Kind switch
        {
            ShippingCandidatesKind.Ok => Ok(result.Candidates),
            ShippingCandidatesKind.Stale => Problem(title: "stale", detail: "Bilgi değişti; listeyi yenileyin.",
                statusCode: StatusCodes.Status409Conflict),
            ShippingCandidatesKind.ModeOff => Problem(title: "mode-off", detail: "Satış senkronu kapalı; 'Elle gir' kullanın.",
                statusCode: StatusCodes.Status409Conflict),
            ShippingCandidatesKind.TooMany => Problem(title: "too-many-candidates",
                detail: "Müşterinin bağsız sipariş sayısı aday sınırını aşıyor.", statusCode: StatusCodes.Status409Conflict),
            _ => NotFound(),
        };
    }

    /// <summary>Masaüstünün kargo kararı (sınıf özeti, <c>decide</c>): gövde, banka lisansı, servis.</summary>
    /// <param name="stepId">Kargo adımı.</param>
    /// <param name="request">Karar, adımın jetonu, dosyanın sürümü, istek kimliği ve seçim.</param>
    /// <param name="ct">İptal.</param>
    [HttpPost("{stepId:guid}/decide")]
    [PanelAccess(PanelAudience.OwnerOnly)]
    public async Task<IActionResult> Decide(Guid stepId, [FromBody] ShippingDecideRequest request, CancellationToken ct)
    {
        var tokens = request.OrderIds;
        if (request.Decision is null || request.StepVersion is not { } stepVersion || request.RequestId is not { } requestId
            || requestId == Guid.Empty
            || tokens is not null && tokens.Any(t => t is null || t.Id is not { } id || id == Guid.Empty || t.Version is null))
            return Problem(title: "invalid-request",
                detail: "decision, stepVersion ve requestId gerekli; seçilen her sipariş Id ve sürüm taşır.",
                statusCode: StatusCodes.Status400BadRequest);
        if (!PaymentShipmentStepRules.TryParseDecision(request.Decision, out var decision))
            return InvalidDecision();

        var license = await PanelBankLicenseScopeFilter.ResolveAsync(HttpContext, reader, ct);
        if (license is not { } licenseId) return NotFound();

        var userAgent = Request.Headers.UserAgent.ToString();
        var input = new ShippingDecideInput(decision, stepVersion, request.ShipmentVersion, requestId,
            tokens?.Select(t => new ShippingOrderToken(t.Id!.Value, t.Version!.Value)).ToList(), userAgent);
        var reply = await decisions.DecideAsync(licenseId, stepId, input, BankActor.From(User, userAgent), ct);
        return reply.Kind switch
        {
            ShippingDecideKind.Ok => Ok(reply.Result),
            ShippingDecideKind.Stale => Problem(title: "stale", detail: "Bilgi değişti; listeyi yenileyin.",
                statusCode: StatusCodes.Status409Conflict),
            ShippingDecideKind.ModeOff => Problem(title: "mode-off", detail: "Satış senkronu kapalı; 'Elle gir' kullanın.",
                statusCode: StatusCodes.Status409Conflict),
            ShippingDecideKind.SiblingPending => Problem(title: "sibling-pending",
                detail: "Siparişlerin bir kısmı henüz kargo dosyasına bağlanmadı; birazdan yeniden deneyin.",
                statusCode: StatusCodes.Status409Conflict),
            ShippingDecideKind.InvalidRequest => Problem(title: "invalid-request",
                detail: "Seçimli nedende orderIds gerekli; Id yinelenmez, aday sınırı aşılmaz.", statusCode: StatusCodes.Status400BadRequest),
            ShippingDecideKind.InvalidDecision => InvalidDecision(),
            ShippingDecideKind.OrdersNotAllowed => Problem(title: "orders-not-allowed",
                detail: "Bu nedende sipariş seçilmez: donmuş küme bağlanır.", statusCode: StatusCodes.Status400BadRequest),
            _ => NotFound(),
        };
    }

    /// <summary>400 <c>invalid-decision</c>: bilinmeyen ya da adımın nedenine uymayan karar (§4.6.2 "Geçerlilik").</summary>
    private ObjectResult InvalidDecision() =>
        Problem(title: "invalid-decision", detail: "Karar bu adımın nedenine uymuyor.", statusCode: StatusCodes.Status400BadRequest);
}
