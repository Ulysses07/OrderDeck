using System.Security.Claims;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Payments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// OrderDeck Panel mobile app için ödeme (dekont) sorgulama ve onay/red
/// işlemleri. Yayıncı sadece kendi lisansının ödemelerini görür/yönetir.
/// Kararı ve yan etkilerini <see cref="PaymentApprovalService"/> yürütür.
///
/// Bu PR'da Payment satırlarının nasıl OLUŞTURULDUĞU dahil değil — sonraki
/// PR'larda WPF App outbox (PDF parse sonucu) veya customer mobile app
/// (dekont upload) tarafından create edilecek.
/// <para><b>Onay ve Aynı/Ayrı ödeme (banka havalesi spec'i 2026-10-10 §4.4, §2.7; S3b planı Görev 10, Karar 11; kontrolcü kararı
/// K-10a).</b> <c>POST {id}/approve</c> gövdesiz çağrılabilir (panelin bugünkü isteği: veri yok, Content-Type yok); gövde varsa
/// <c>{bankChoice?, bankPaymentIds?}</c>: <c>bankChoice</c> ordinal küçük harf <c>same</c> ("Aynı ödeme", tek Id) ya da
/// <c>separate</c> ("Ayrı ödeme", ekranda gösterilen adayların Id'leri). Bilinmeyen değer, <c>same</c> ile Id sayısının 1 olmaması ya
/// da <c>bankChoice</c>'suz dolu <c>bankPaymentIds</c> 400 <c>invalid-request</c>, hiçbir şey yazılmaz. Onay ve "Aynı ödeme" 204;
/// aynı tutarda banka kaynaklı onaylı ödeme varken seçimsiz ya da bayat "Ayrı" istek 409 <c>bank-payment-choice-required</c>
/// (uzantı <c>candidates[{paymentId, amount, paidAt, approvalSource}]</c>: ad ve IBAN yok); bayat "Aynı" ve iki denemede de
/// eşzamanlı yazı 409 <c>stale</c>; karara bağlanmış dekont bugünkü gibi 409 <c>not-pending</c>. Personelde onaylayan personel
/// (<see cref="TenantClaims.GetOperatorId"/>) de yazılır.</para>
/// </summary>
[ApiController]
[Route("api/panel/payments")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelPaymentsController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly PaymentApprovalService _approvals;

    public PanelPaymentsController(LicenseDbContext db, PaymentApprovalService approvals)
    {
        _db = db;
        _approvals = approvals;
    }

    public sealed record PaymentDto(
        Guid Id,
        Guid LicenseId,
        string PayerName,
        decimal Amount,
        DateTimeOffset PaidAt,
        string ReferansNo,
        string Status,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ApprovedAt,
        DateTimeOffset? RejectedAt,
        string? RejectReason,
        string ShipmentDirective);   // Kargo PR E: "normal" | "hold" | "recipientpays"

    /// <summary>
    /// GET /api/panel/payments?status=pending|approved|rejected&amp;directive=normal|hold|recipientpays&amp;take=50.
    /// Kargo PR E: directive filtre eklendi. Bekleyen Kargolar tab'ı status=approved&amp;directive=hold,
    /// Alıcı Ödemeli tab'ı status=approved&amp;directive=recipientpays kullanır.
    /// </summary>
    [HttpGet]
    [PanelAccess(PanelSection.Payments)]
    public async Task<IActionResult> List(
        [FromQuery] string? status,
        [FromQuery] string? directive,
        [FromQuery] int take = 50,
        CancellationToken ct = default)
    {
        var customerId = User.GetTenantCustomerId();
        take = Math.Clamp(take, 1, 200);

        // Yalnız dekont (izin listesi; tasarım §2.3, S2b): banka onayları havale listesinde (Onaylananlar) görünür. Banka satırını
        // "Evet" yazar (karar servisi).
        var query = _db.Payments
            .Where(p => p.License.CustomerId == customerId && p.Source == PaymentSource.Receipt);

        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!TryParseStatus(status, out var parsedStatus))
                return Problem(title: "invalid-status", statusCode: 400);
            query = query.Where(p => p.Status == parsedStatus);
        }

        if (!string.IsNullOrWhiteSpace(directive))
        {
            if (!TryParseDirective(directive, out var parsedDirective))
                return Problem(title: "invalid-directive", statusCode: 400);
            query = query.Where(p => p.ShipmentDirective == parsedDirective);
        }

        var rows = await query
            .OrderByDescending(p => p.CreatedAt)
            .Take(take)
            .Select(p => new PaymentDto(
                p.Id, p.LicenseId, p.PayerName, p.Amount, p.PaidAt, p.ReferansNo,
                p.Status.ToString().ToLowerInvariant(),
                p.CreatedAt, p.ApprovedAt, p.RejectedAt, p.RejectReason,
                p.ShipmentDirective.ToString().ToLowerInvariant()))
            .ToListAsync(ct);

        return Ok(rows);
    }

    /// <summary>Dekont onayının gövdesi (sınıf özeti, "Onay ve Aynı/Ayrı ödeme"): Aynı/Ayrı ödeme seçimi.</summary>
    /// <param name="BankChoice"><c>same</c> ya da <c>separate</c> (ordinal küçük harf); boşsa seçim yok.</param>
    /// <param name="BankPaymentIds"><c>same</c>'de tek Id (dekontun tekrarı olduğu banka ödemesi), <c>separate</c>'te ekranda
    /// gösterilen adayların Id'leri; seçim yokken dolu gönderilmez.</param>
    public sealed record ReceiptApproveRequest(string? BankChoice, IReadOnlyList<Guid>? BankPaymentIds);

    /// <summary>Dekont onayı (sınıf özeti, "Onay ve Aynı/Ayrı ödeme"): gövde isteğe bağlı.</summary>
    /// <param name="id">Dekont.</param>
    /// <param name="request">Aynı/Ayrı ödeme seçimi; gövdesiz istekte boş.</param>
    /// <param name="ct">İptal.</param>
    [HttpPost("{id:guid}/approve")]
    [PanelAccess(PanelSection.Payments)]
    public async Task<IActionResult> Approve(Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ReceiptApproveRequest? request, CancellationToken ct)
    {
        if (!TryBankChoice(request, out var choice))
            return Problem(title: "invalid-request",
                detail: "bankChoice same ya da separate olmalı; same tek bankPaymentIds taşır, bankPaymentIds yalnız bankChoice ile "
                    + "gönderilir.", statusCode: StatusCodes.Status400BadRequest);
        var result = await _approvals.ApproveAsync(id, User.GetTenantCustomerId(), User.GetOperatorId(), choice, ct);
        return result.Outcome switch
        {
            PaymentDecisionOutcome.SameAsBank => NoContent(),
            PaymentDecisionOutcome.BankChoiceRequired => BankChoiceRequired(result.Candidates),
            PaymentDecisionOutcome.Conflict =>
                Problem(title: "stale", detail: "Ödeme bu arada değişti; listeyi yenileyin.", statusCode: StatusCodes.Status409Conflict),
            _ => DecisionResult(result.Outcome),
        };
    }

    public sealed record RejectRequest(string? Reason);

    [HttpPost("{id:guid}/reject")]
    [PanelAccess(PanelSection.Payments)]
    public async Task<IActionResult> Reject(Guid id, [FromBody] RejectRequest req, CancellationToken ct)
        => DecisionResult(await _approvals.RejectAsync(id, User.GetTenantCustomerId(), req?.Reason, ct));

    private IActionResult DecisionResult(PaymentDecisionOutcome outcome) => outcome switch
    {
        PaymentDecisionOutcome.Decided => NoContent(),
        PaymentDecisionOutcome.NotFound => NotFound(),
        PaymentDecisionOutcome.NotPending =>
            Problem(title: "not-pending", detail: "Bu ödeme zaten karara bağlanmış.", statusCode: 409),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
    };

    /// <summary>Onay gövdesinin seçimi (sınıf özeti, "Onay ve Aynı/Ayrı ödeme"; kontrolcü kararı K-10a): gövde ya da
    /// <c>bankChoice</c> yoksa seçim yok (dolu <c>bankPaymentIds</c> geçersiz); <c>same</c> tek Id ister; <c>separate</c> Id listesini
    /// olduğu gibi taşır (boş da olabilir). Bilinmeyen değerde false: uç 400 döner, hiçbir şey yazılmaz.</summary>
    private static bool TryBankChoice(ReceiptApproveRequest? request, out ReceiptBankChoice? choice)
    {
        choice = null;
        var ids = request?.BankPaymentIds ?? [];
        switch (request?.BankChoice)
        {
            case null:
                return ids.Count == 0;
            case "same" when ids.Count == 1:
                choice = new ReceiptBankChoice(Same: true, ids);
                return true;
            case "separate":
                choice = new ReceiptBankChoice(Same: false, ids);
                return true;
            default:
                return false;
        }
    }

    /// <summary>409 <c>bank-payment-choice-required</c> (sınıf özeti, "Onay ve Aynı/Ayrı ödeme"): güncel banka kaynaklı adaylar, yalnız
    /// ödeme Id'si, tutar, ödeme anı ve onay kaynağı (küçük harf); ad ve IBAN yok.</summary>
    private ObjectResult BankChoiceRequired(IReadOnlyList<BankApprovedCandidate> candidates)
    {
        var conflict = Problem(title: "bank-payment-choice-required",
            detail: "Bu tutarda havaleyle onaylanmış ödeme var; web panelinden ya da güncel uygulamadan Aynı ödeme / Ayrı ödeme seçin.",
            statusCode: StatusCodes.Status409Conflict);
        ((ProblemDetails)conflict.Value!).Extensions["candidates"] = candidates
            .Select(c => new
            {
                paymentId = c.PaymentId, amount = c.Amount, paidAt = c.PaidAt,
                approvalSource = c.Source.ToString().ToLowerInvariant(),
            })
            .ToList();
        return conflict;
    }

    private static bool TryParseStatus(string raw, out PaymentStatus result)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "pending": result = PaymentStatus.Pending; return true;
            case "approved": result = PaymentStatus.Approved; return true;
            case "rejected": result = PaymentStatus.Rejected; return true;
            default: result = PaymentStatus.Pending; return false;
        }
    }

    private static bool TryParseDirective(string raw, out ShipmentDirective result)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "normal": result = ShipmentDirective.Normal; return true;
            case "hold": result = ShipmentDirective.Hold; return true;
            case "recipientpays": result = ShipmentDirective.RecipientPays; return true;
            default: result = ShipmentDirective.Normal; return false;
        }
    }

}
