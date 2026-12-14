using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Beklenti uçları (banka havalesi spec'i 2026-10-10 §6, §2.7, §4.2, §5.3; S3b planı Görev 14, Karar 4, 17). S3b'de yalnız tek
/// tahsisin geri alınması; açık beklentiler, "Kalanı sil", "İptal" ve banka dışı kapanış S5'te. Panel ve WPF aynı ucu Bearer-Customer
/// jetonuyla çağırır; yazımı <see cref="BankPaymentDecisionService.ReverseAllocationAsync"/> yapar.
/// <list type="bullet">
///   <item><c>POST allocations/{id}/reverse {requestId}</c> — yanlış onaylanan dekontun tahsisini tek başına geri alır (§4.2 son
///   paragrafı): tahsis <c>ReversedAt</c> alır, tahsisin kapsamının vazgeçilmemiş kayıtlarının jetonu artar (§5.3), olay
///   <c>AllocationReversed</c> yazılır; ödeme onaylı kalır, istek yeniden açılır (tahsissiz ödeme yüzünden işaretli ve seçilmemiş gelir).
///   <c>{id}</c> = tahsis (<c>bank-transfers/{id}/requests</c>'in ve listenin <c>allocations</c> satırının <c>id</c>'si). Başarı 200
///   <see cref="AllocationReverseResultDto"/>.</item>
/// </list>
/// <para><b>Sıra ve kodlar (Karar 4, 17).</b> Yalnız sahip: personel 403 <c>owner-only</c> (panelin mevcut deseni; eylemin ilk
/// sınaması); stok personeli 403 <c>stock-staff-forbidden</c> (uç <c>[AllowStockStaff]</c> taşımaz, <see cref="StockStaffScopeFilter"/>).
/// Gövde: <c>requestId</c> yoksa ya da boş Guid ise 400 <c>invalid-request</c>. Servis: tahsis kiracının bir lisansında değilse,
/// bilinmiyorsa ya da türü <c>Payment</c> değilse (ödemesiz türler S5'e dek yazılmaz) 404; ödemesi bankadan onaylanmışsa (onaylı ∧
/// <c>BankHuman</c>/<c>BankAuto</c>: banka satırı ya da "Evet" dekontu; Karar 11 a) 409 <c>use-bank-revert</c> (§6: tahsisi yalnız
/// havale onayının geri alınmasıyla, kargo adımı ve fazla ona bağlıdır); geri alınmış tahsiste başka <c>requestId</c> ya da iki
/// denemede de eşzamanlı yazı 409 <c>stale</c>. Aynı <c>requestId</c> yinelenirse ilk yanıt döner (aynı geri alma anı), hiçbir şey
/// yazılmaz. Reddedilen istek hiçbir şey yazmaz.</para>
/// <para><b>Gövde bağlaması <c>owner-only</c>'den önce.</b> Sahip sınaması eylemin içindedir, <c>requestId</c> sınamasından önce.
/// Bağlanamayan gövde (boş ya da geçersiz JSON, Guid olmayan <c>requestId</c>) eyleme ulaşmaz, <c>[ApiController]</c> reddeder: 400
/// <c>ValidationProblem</c> (içerik türü eksik ya da JSON değilse 415); personel de <c>owner-only</c> değil bunu alır. Hiçbir şey
/// yazılmaz.</para>
/// <para><b>Üç hâlde açık (§2.7).</b> Hâl kapısı yok: beklenti uçları banka hareketine dokunmaz, sorular kapalıyken ya da bağlantı
/// durdurulmuşken de yanlış tahsis geri alınabilir. Prod'da tahsis yoktur (dekont tahsisi bayrak açıkken, "Evet" yalnız
/// <c>enabled</c>'da yazar; hiçbir lisansta sorular açık değil): uç verisizdir, her çağrı yazımsız 404.</para>
/// <para>Hata detayları Türkçe, kişisel veri yok (tahsis Id'si de detaya yazılmaz).</para>
/// </summary>
[ApiController]
[Route("api/panel/payment-expectations")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
[TypeFilter(typeof(PanelBankLicenseScopeFilter), Arguments = new object[] { true })]
public sealed class PanelPaymentExpectationsController(BankPaymentDecisionService decisions) : ControllerBase
{
    /// <summary>Tek tahsisin geri alınması (sınıf özeti): gövde bağlaması (çerçeve), sahip, <c>requestId</c>, servis; hâl kapısı
    /// yok.</summary>
    /// <param name="id">Tahsis (<c>PaymentExpectationAllocation.Id</c>).</param>
    /// <param name="request">İstek kimliği.</param>
    /// <param name="ct">İptal.</param>
    [HttpPost("allocations/{id:guid}/reverse")]
    public async Task<IActionResult> ReverseAllocation(Guid id, [FromBody] AllocationReverseRequest request, CancellationToken ct)
    {
        if (User.IsOperator())
            return Problem(title: "owner-only", detail: "Tahsisi yalnız hesap sahibi geri alabilir.",
                statusCode: StatusCodes.Status403Forbidden);
        if (request.RequestId is not { } key || key == Guid.Empty)
            return Problem(title: "invalid-request", detail: "requestId gerekli.", statusCode: StatusCodes.Status400BadRequest);

        var reply = await decisions.ReverseAllocationAsync(User.GetTenantCustomerId(), id, key,
            BankActor.From(User, Request.Headers.UserAgent.ToString()), ct,
            expectedLicenseId: PanelBankLicenseScopeFilter.VerifiedLicenseId(HttpContext));
        return reply.Kind switch
        {
            AllocationReverseKind.Ok => Ok(new AllocationReverseResultDto(reply.AllocationId!.Value, reply.ReversedAt!.Value)),
            AllocationReverseKind.UseBankRevert => Problem(title: "use-bank-revert",
                detail: "Bankadan onaylanmış ödemenin tahsisi yalnız havale onayının geri alınmasıyla geri alınır.",
                statusCode: StatusCodes.Status409Conflict),
            AllocationReverseKind.Stale => Problem(title: "stale", detail: "Tahsis bu arada değişti; listeyi yenileyin.",
                statusCode: StatusCodes.Status409Conflict),
            _ => NotFound(),
        };
    }
}

/// <summary>Tek tahsisin geri alınmasının isteği (<c>POST /api/panel/payment-expectations/allocations/{id}/reverse</c>; §6, §3).</summary>
/// <param name="RequestId">İstemcinin ürettiği istek kimliği (boş Guid geçersiz; yoksa 400 <c>invalid-request</c>): yinelenen istek ilk
/// yanıtı alır (§3).</param>
public sealed record AllocationReverseRequest(Guid? RequestId);

/// <summary>Tek tahsisin geri alınmasının 200 yanıtı (§6; S3b planı Görev 14): geri alınan tahsis ve geri almanın anı. Aynı istek kimliği
/// yinelenirse ilk yanıt döner (<c>AllocationReversed</c> olayından, aynı an).</summary>
public sealed record AllocationReverseResultDto(Guid AllocationId, DateTimeOffset ReversedAt);
