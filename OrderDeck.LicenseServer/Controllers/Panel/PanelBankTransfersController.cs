using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Banka havalesi soruları: liste, sayaç, "Başka müşteri" seçicisi ve seçilen kişinin istekleri (banka havalesi spec'i 2026-10-10
/// §6, §2.7, §4.2, §4.4, §12; S3a planı Görev 15-16, Karar 16-19). Panel ve WPF aynı uçları Bearer-Customer jetonuyla çağırır.
/// Okumayı <see cref="BankTransferReader"/>, müşteri aramasını <see cref="BankCustomerSearch"/> yapar; öbür karar uçları
/// (decline/dismiss/restore) sonraki görevdedir.
/// <list type="bullet">
///   <item><c>GET ?state=awaiting|unmatched|approved|dismissed&amp;cursor=&amp;take=50</c> — <c>awaiting</c> ve <c>unmatched</c>
///   en eskiden (<c>OccurredAt</c>), <c>dismissed</c> en yeniden, <c>approved</c> karar anı (<c>DecidedAt</c>) en yeniden; eşitlikte
///   hareket Id'si, <c>TickCursor</c> imleci (Karar 19). <c>take</c> 1-50'ye kırpılır: §6 yalnız varsayılan 50'yi verir, sayfanın her
///   satırı önerinin istekleri, izleri ve adayları için ayrı okumalar ister; daha büyük sayfa yalnız yanıtı uzatırdı. Geçersiz ya da
///   eksik <c>state</c> 400 <c>invalid-state</c>.</item>
///   <item><c>GET count</c> — sayaç (§6): her hâlde döner, okuma denetimi yazmaz.</item>
///   <item><c>POST customers {q}</c> — "Başka müşteri" seçicisi (§6): banka lisansının asıl, silinmemiş kayıtlarında kullanıcı
///   adı, ad soyad ve görünen ad araması, yöneticinin elle eşle kutusuyla aynı gövde; en çok <see cref="CustomerSearchMaxResults"/>
///   sonuç, normalleşmiş sorgu 2 karakterden kısaysa boş. POST'tur: ad parçası URL'ye ve erişim günlüğüne girmez; sorgu da sonuç da
///   günlüğe yazılmaz. Id projeksiyon Id'sinin hex'idir (<see cref="BankCustomerRef"/> ile aynı biçim).</item>
///   <item><c>GET {id}/requests?wpfCustomerId=</c> — seçilen kişinin istekleri ve bu havaleye göre varsayılan seçim, listedekiyle
///   aynı alanlar; dekont adayları seçilen kişinin ya da müşterisi bilinmeyenler ve ilk değerlendirmenin dekontu (§4.4). <c>{id}</c>
///   = <c>BankTransactionId</c>, hareket banka lisansında olmalı; <c>wpfCustomerId</c> kiracının banka lisansındaki kaydı
///   olmalı, kopya Id'si asıl kayda çözülür (<see cref="CustomerIdResolver.LocateForTenantAsync"/>; sahiplik kopyanın kendi
///   lisansından). Biri tutmazsa 404.</item>
/// </list>
/// <para><b>Üç hâl (§2.7).</b> Soru listeleri (<c>awaiting</c>, <c>unmatched</c>, <c>dismissed</c>) yalnız <c>enabled</c>'da dolar;
/// <c>stopped</c> ve <c>off</c>'ta boş sayfa döner (409 yalnız karar uçlarında). Onaylananlar her hâlde açıktır (geri alma oradan),
/// <c>enabled</c> değilken yalnız ödeme alanlarıyla: hareket metni, maskeli IBAN, öneri, nedenler, adaylar ve istekler dönmez.
/// Seçici ve <c>requests</c> karar ucudur (<see cref="BankQuestionGate.ReadAsync"/>): <c>stopped</c>'ta 409
/// <c>matching-stopped</c> (KVKK K-6: durdurulan bağlantının verisi işlenmez), <c>off</c>'ta 409 <c>questions-off</c>.</para>
/// <para><b>Onaylananlar S3a'da yalnız <c>ClosedByReceipt</c>'tir</b> (Karar 19): son 30 gün, personelde son 48 saat (§7), karar
/// anına göre. §6 bankadan onaylanan ödemeleri de (<c>Payment</c>, <c>ApprovalSource</c> <c>BankHuman</c>/<c>BankAuto</c>) sayar; S3a
/// banka onayı yazmaz, onları <c>Payment</c>'tan okumak S3b'nin işidir. <c>revertable</c> aynı sorgudur.</para>
/// <para><b>Panel lisansı (Karar 16).</b> Kiracının bağlantılı ya da <c>BankQuestionsSince</c>'i dolu lisanslarından <c>IssuedAt</c>
/// en eskisi; süre ve iptal süzgeci yok (<see cref="PanelLicenseScope"/> süresi dolmuş lisansı dışlardı, Onaylananlar her hâlde
/// açık). Böyle lisans yoksa sayaç <c>false</c>/0/boş, listeler ve seçici boş, <c>requests</c> 404.</para>
/// <para><b>Okuma denetimi (Karar 18; §6, §12).</b> Liste en az bir satır döndürünce sayfa başına bir <c>ListViewed</c> olayı
/// yazılır (aktör, personel Id'si, yüzey, durum, listelenen hareket Id'leri; <see cref="BankActor.From"/>); boş sayfa, sayaç,
/// seçici ve <c>requests</c> yazmaz (hareket metni ve IBAN döndürmezler). Kod ve metinler, maskeleme ve alan kuralları
/// <see cref="BankTransferReader"/>'dadır.</para>
/// <para>Uçlar <c>[AllowStockStaff]</c> taşımaz (§6): stok personeli 403 alır (<see cref="StockStaffScopeFilter"/>). Hash, RawJson,
/// gönderen adı ve vergi özeti hiçbir zaman dönmez.</para>
/// </summary>
[ApiController]
[Route("api/panel/bank-transfers")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelBankTransfersController(
    BankTransferReader reader,
    LicenseDbContext db,
    CustomerIdResolver customerIds,
    IOptions<BankOptions> bank) : ControllerBase
{
    /// <summary>Sayfanın en çok satırı ve varsayılanı (§6 <c>take=50</c>).</summary>
    public const int MaxTake = 50;

    /// <summary>Seçicinin en çok sonucu (§6); yöneticinin elle eşle kutusunda 10.</summary>
    public const int CustomerSearchMaxResults = 20;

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

    /// <summary>"Başka müşteri" seçicisi (sınıf özeti): banka lisansı yoksa boş, <c>enabled</c> değilse 409.</summary>
    [HttpPost("customers")]
    public async Task<IActionResult> Customers([FromBody] BankCustomerSearchRequest request, CancellationToken ct)
    {
        var license = await reader.BankLicenseAsync(User.GetTenantCustomerId(), ct);
        if (license is not { } licenseId) return Ok(Array.Empty<BankCustomerHitDto>());
        if (await ClosedAsync(licenseId, ct) is { } closed) return closed;
        var hits = await BankCustomerSearch.SearchAsync(db, licenseId, request.Q, CustomerSearchMaxResults, ct);
        return Ok(hits.Select(h => new BankCustomerHitDto(h.Id.ToString("N"), h.Username, h.Name, h.Platform)).ToList());
    }

    /// <summary>Seçilen kişinin istekleri (sınıf özeti): banka lisansı yoksa, hareket ya da müşteri banka lisansında değilse 404;
    /// <c>enabled</c> değilse 409.</summary>
    /// <param name="id">Banka hareketi (<c>BankTransactionId</c>).</param>
    /// <param name="wpfCustomerId">Seçilen müşteri: projeksiyon Id'si (seçicinin hex'i ya da tireli), kopya da olabilir.</param>
    /// <param name="ct">İptal.</param>
    [HttpGet("{id:guid}/requests")]
    public async Task<IActionResult> Requests(Guid id, [FromQuery] Guid wpfCustomerId, CancellationToken ct)
    {
        var tenant = User.GetTenantCustomerId();
        var license = await reader.BankLicenseAsync(tenant, ct);
        if (license is not { } licenseId) return NotFound();
        if (await ClosedAsync(licenseId, ct) is { } closed) return closed;
        if (await customerIds.LocateForTenantAsync(tenant, wpfCustomerId, ct) is not { } customer
            || customer.LicenseId != licenseId)
            return NotFound();
        var requests = await reader.RequestsAsync(licenseId, id, customer.CanonicalId, DateTimeOffset.UtcNow, ct);
        return requests is null ? NotFound() : Ok(requests);
    }

    /// <summary>Karar uçlarının hâl kapısı (sınıf özeti, "Üç hâl"): <c>enabled</c>'da null, öbür hâllerde 409.</summary>
    private async Task<IActionResult?> ClosedAsync(Guid licenseId, CancellationToken ct) =>
        (await BankQuestionGate.ReadAsync(db, licenseId, bank.Value, ct)).State switch
        {
            BankQuestionState.Enabled => null,
            BankQuestionState.Stopped => Problem(title: "matching-stopped", detail: "Banka bağlantısı durduruldu.",
                statusCode: StatusCodes.Status409Conflict),
            _ => Problem(title: "questions-off", detail: "Havale soruları kapalı.", statusCode: StatusCodes.Status409Conflict),
        };
}
