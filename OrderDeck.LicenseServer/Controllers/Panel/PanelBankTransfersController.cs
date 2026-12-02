using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Banka havalesi soruları: liste ve sayaç (banka havalesi spec'i 2026-10-10 §6, §2.7, §12; S3a planı Görev 15, Karar 16-19). Panel
/// ve WPF aynı uçları Bearer-Customer jetonuyla çağırır. Okumayı <see cref="BankTransferReader"/> yapar; karar uçları (seçici,
/// <c>requests</c>, decline/dismiss/restore) sonraki görevlerdedir.
/// <list type="bullet">
///   <item><c>GET ?state=awaiting|unmatched|approved|dismissed&amp;cursor=&amp;take=50</c> — <c>awaiting</c> ve <c>unmatched</c>
///   en eskiden (<c>OccurredAt</c>), <c>dismissed</c> en yeniden, <c>approved</c> karar anı (<c>DecidedAt</c>) en yeniden; eşitlikte
///   hareket Id'si, <c>TickCursor</c> imleci (Karar 19). <c>take</c> 1-50'ye kırpılır: §6 yalnız varsayılan 50'yi verir, sayfanın her
///   satırı önerinin istekleri, izleri ve adayları için ayrı okumalar ister; daha büyük sayfa yalnız yanıtı uzatırdı. Geçersiz ya da
///   eksik <c>state</c> 400 <c>invalid-state</c>.</item>
///   <item><c>GET count</c> — sayaç (§6): her hâlde döner, okuma denetimi yazmaz.</item>
/// </list>
/// <para><b>Üç hâl (§2.7).</b> Soru listeleri (<c>awaiting</c>, <c>unmatched</c>, <c>dismissed</c>) yalnız <c>enabled</c>'da dolar;
/// <c>stopped</c> ve <c>off</c>'ta boş sayfa döner (409 yalnız karar uçlarında). Onaylananlar her hâlde açıktır (geri alma oradan),
/// <c>enabled</c> değilken yalnız ödeme alanlarıyla: hareket metni, maskeli IBAN, öneri, nedenler, adaylar ve istekler dönmez.</para>
/// <para><b>Onaylananlar S3a'da yalnız <c>ClosedByReceipt</c>'tir</b> (Karar 19): son 30 gün, personelde son 48 saat (§7), karar
/// anına göre. §6 bankadan onaylanan ödemeleri de (<c>Payment</c>, <c>ApprovalSource</c> <c>BankHuman</c>/<c>BankAuto</c>) sayar; S3a
/// banka onayı yazmaz, onları <c>Payment</c>'tan okumak S3b'nin işidir. <c>revertable</c> aynı sorgudur.</para>
/// <para><b>Panel lisansı (Karar 16).</b> Kiracının bağlantılı ya da <c>BankQuestionsSince</c>'i dolu lisanslarından <c>IssuedAt</c>
/// en eskisi; süre ve iptal süzgeci yok (<see cref="PanelLicenseScope"/> süresi dolmuş lisansı dışlardı, Onaylananlar her hâlde
/// açık). Böyle lisans yoksa sayaç <c>false</c>/0/boş ve listeler boş.</para>
/// <para><b>Okuma denetimi (Karar 18; §6, §12).</b> Liste en az bir satır döndürünce sayfa başına bir <c>ListViewed</c> olayı
/// yazılır (aktör, personel Id'si, yüzey, durum, listelenen hareket Id'leri; <see cref="BankActor.From"/>); boş sayfa ve sayaç
/// yazmaz. Kod ve metinler, maskeleme ve alan kuralları <see cref="BankTransferReader"/>'dadır.</para>
/// <para>Uçlar <c>[AllowStockStaff]</c> taşımaz (§6): stok personeli 403 alır (<see cref="StockStaffScopeFilter"/>). Hash, RawJson,
/// gönderen adı ve vergi özeti hiçbir zaman dönmez.</para>
/// </summary>
[ApiController]
[Route("api/panel/bank-transfers")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelBankTransfersController(BankTransferReader reader) : ControllerBase
{
    /// <summary>Sayfanın en çok satırı ve varsayılanı (§6 <c>take=50</c>).</summary>
    public const int MaxTake = 50;

    /// <summary>Havale listesinin bir sayfası (sınıf özeti).</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? state, [FromQuery] string? cursor,
        [FromQuery] int take = MaxTake, CancellationToken ct = default)
    {
        var normalized = state?.Trim().ToLowerInvariant();
        if (normalized is null || !BankTransferReader.States.Contains(normalized))
            return Problem(title: "invalid-state",
                detail: "Liste awaiting, unmatched, approved ya da dismissed olmalı.", statusCode: StatusCodes.Status400BadRequest);

        var license = await reader.BankLicenseAsync(User.GetTenantCustomerId(), ct);
        if (license is not { } licenseId) return Ok(new BankTransferPage([], null));
        return Ok(await reader.ListAsync(licenseId, normalized, cursor, Math.Clamp(take, 1, MaxTake),
            BankActor.From(User, Request.Headers.UserAgent.ToString()), ct));
    }

    /// <summary>Sayaç (sınıf özeti): personelde Onaylananlar penceresi 48 saat.</summary>
    [HttpGet("count")]
    public async Task<IActionResult> Count(CancellationToken ct)
    {
        var license = await reader.BankLicenseAsync(User.GetTenantCustomerId(), ct);
        return Ok(await reader.CountAsync(license, staff: User.IsOperator(), DateTimeOffset.UtcNow, ct));
    }
}
