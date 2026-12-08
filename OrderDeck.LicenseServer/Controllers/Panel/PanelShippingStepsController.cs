using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Shipping;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Kargo adımı uçları (banka havalesi spec'i 2026-10-10 §6 <c>shipping-steps</c>, §2.7, §4.6.2, §4.6.3; S3d planı Görev 10, Karar 10,
/// 22, 24). §6'nın üç ucu bu denetleyicidedir: liste ve sipariş seçme kartının aday ucu burada; masaüstünün kararı
/// (<c>POST {stepId}/decide</c>) S3d planının Görev 11'iyle eklenir. Panel yalnız listeyi okur; B-W1'in "Kargo kararı bekleyenler"
/// kartı üçünü de çağırır (Bearer-Customer, panel ve WPF aynı uçlar).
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
/// </list>
/// <para><b>Üç hâl (§2.7).</b> Kargo adımı uçları verilmiş kararı düzeltir: üç hâlde de açıktır (<c>enabled</c>, <c>stopped</c>,
/// <c>off</c>); soruların hâl kapısı yoktur. Kill switch onları da kapatsaydı takılı kargo adımı kapatılamazdı.</para>
/// <para><b>Panel lisansı (S3a Karar 16).</b> Uçlar kiracının panel lisansınındır (<see cref="BankTransferReader.BankLicenseAsync"/>,
/// havale uçlarıyla aynı tanım): çok lisanslı kiracıda adımın başka lisansta olması 404'tür.</para>
/// <para><b>Veri.</b> Ad (FullName), görünen ad ve mesaj metni hiçbir uçta dönmez; kullanıcı adı yalnız listenin müşterisinde (silinmiş
/// müşteride boş), aday ucunda dönmez (§6). Okuma denetimi yazılmaz: hareket metni ve IBAN dönmez (S3a Karar 18 emsali). Uçlar
/// <c>[AllowStockStaff]</c> taşımaz: personel listeyi okur ve karar verir (§16-1), stok personeli 403 alır
/// (<see cref="StockStaffScopeFilter"/>).</para>
/// <para>Prod'da canlı ve verisiz: karar katmanı uyurken adım doğmaz, liste boş, aday ucu 404.</para>
/// </summary>
[ApiController]
[Route("api/panel/bank-transfers/shipping-steps")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelShippingStepsController(
    BankTransferReader reader,
    ShippingStepReader steps,
    ShippingStepCandidates candidates) : ControllerBase
{
    /// <summary>Bekleyen kargo adımları (sınıf özeti).</summary>
    /// <param name="state">Yalnız <c>pending</c>.</param>
    /// <param name="ct">İptal.</param>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? state, CancellationToken ct)
    {
        if (state?.Trim().ToLowerInvariant() != ShippingStepReader.PendingState)
            return Problem(title: "invalid-state", detail: "Liste yalnız pending olabilir.",
                statusCode: StatusCodes.Status400BadRequest);

        var license = await reader.BankLicenseAsync(User.GetTenantCustomerId(), ct);
        if (license is not { } licenseId) return Ok(new ShippingStepListDto([]));
        return Ok(await steps.ListAsync(licenseId, DateTimeOffset.UtcNow, ct));
    }

    /// <summary>Sipariş seçme kartının adayları (sınıf özeti).</summary>
    /// <param name="stepId">Kargo adımı.</param>
    /// <param name="ct">İptal.</param>
    [HttpGet("{stepId:guid}/candidates")]
    public async Task<IActionResult> Candidates(Guid stepId, CancellationToken ct)
    {
        var license = await reader.BankLicenseAsync(User.GetTenantCustomerId(), ct);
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
}
