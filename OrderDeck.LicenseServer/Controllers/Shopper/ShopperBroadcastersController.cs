using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Pagination;
using OrderDeck.LicenseServer.Services.Privacy;
using OrderDeck.LicenseServer.Services.ShopperLinking;
using OrderDeck.LicenseServer.Services.ShopperPayments;

namespace OrderDeck.LicenseServer.Controllers.Shopper;

/// <summary>
/// Shopper-facing broadcaster (yayıncı) endpoint'leri. CodeLookup anonim;
/// diğerleri (join/leave) Bearer-Shopper gerektirir.
/// </summary>
[ApiController]
[Authorize(AuthenticationSchemes = "Bearer-Shopper")]
[Route("api/v1/shopper/broadcasters")]
public sealed class ShopperBroadcastersController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly ShopperPaymentSubmissionService _paymentService;
    private readonly UsernameAliasReader _aliases;
    private readonly ILogger<ShopperBroadcastersController> _log;

    public ShopperBroadcastersController(
        LicenseDbContext db, ShopperPaymentSubmissionService paymentService,
        UsernameAliasReader aliases, ILogger<ShopperBroadcastersController> log)
    {
        _db = db;
        _paymentService = paymentService;
        _aliases = aliases;
        _log = log;
    }

    /// <param name="DataController">Yayıncının veri sorumlusu bilgileri (KVKK K-3, kayıt ekranı); girilmediyse null. JSON adı
    /// (<c>dataController</c>) ve içi (<see cref="DataControllerView"/>) Shopper'ın sözleşmesidir.</param>
    public sealed record CodeLookupResponse(Guid LicenseId, string DisplayName, DataControllerView? DataController);

    public sealed record JoinRequest(string BroadcasterCode, string Platform, string Username);
    public sealed record JoinResponse(BroadcasterSummary[] Broadcasters);

    // Anonim ve numaralandırılabilir: kod uzayı taranarak platformdaki her
    // yayıncının lisans kimliği, müşteri adı ve (girildiyse) veri sorumlusu
    // bilgileri toplanabilir. Sonuncusu bilerek anonim: kayıt ekranı ilgili
    // kişiye veri sorumlusunu kayıttan ÖNCE göstermeli (KVKK m. 10/1-a; şahıs
    // yayıncının adresinin bu yolla açılması avukata soruldu, plan karar 10).
    // Limit, kayıt/giriş ile aynı kovayı kullanıyor — gerçek akışta kullanıcı
    // kodu bir kez yazıp hemen kaydolduğu için çakışma yaratmıyor, tarama ise
    // ilk dakikada duruyor.
    [AllowAnonymous]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("auth-login")]
    [HttpGet("code-lookup")]
    public async Task<IActionResult> CodeLookup([FromQuery] string? code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code))
            return Problem(title: "empty-code", statusCode: 400);

        var normalized = code.Trim().ToLowerInvariant();
        var license = await _db.Licenses
            .Where(l => l.ShopperCode == normalized)
            .Select(l => new { l.Id, l.CustomerId, CustomerName = l.Customer.Name })
            .FirstOrDefaultAsync(ct);
        if (license is null) return NotFound();

        var controller = await DataControllerProfiles.ReadAsync(_db, license.CustomerId, ct);
        return Ok(new CodeLookupResponse(license.Id, license.CustomerName, controller));
    }

    // ── POST /api/v1/shopper/broadcasters/join ────────────────────────────────

    [HttpPost("join")]
    public async Task<IActionResult> Join([FromBody] JoinRequest req, CancellationToken ct)
    {
        // 1. Parse shopperId from claims
        var shopperId = User.GetShopperId();
        if (shopperId is null) return Unauthorized();

        // 2. Load shopper
        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Id == shopperId && s.DeletedAt == null, ct);
        if (shopper is null) return Unauthorized();

        // 3. Validate fields
        if (string.IsNullOrWhiteSpace(req.BroadcasterCode) ||
            string.IsNullOrWhiteSpace(req.Platform) ||
            string.IsNullOrWhiteSpace(req.Username))
            return Problem(title: "invalid-input", statusCode: 400);

        // 4. Lookup license by ShopperCode
        var normalizedCode = req.BroadcasterCode.Trim().ToLowerInvariant();
        var license = await _db.Licenses
            .Include(l => l.Customer)
            .Where(l => l.ShopperCode == normalizedCode)
            .FirstOrDefaultAsync(ct);
        if (license is null)
            return Problem(title: "invalid-code", statusCode: 404);

        // 5. Check active link for (ShopperId, LicenseId)
        var existingActiveLink = await _db.ShopperBroadcasterLinks
            .FirstOrDefaultAsync(l => l.ShopperId == shopperId && l.LicenseId == license.Id && l.LeftAt == null, ct);
        if (existingActiveLink is not null)
            return Problem(title: "already-linked", statusCode: 409);

        // 6. Match WpfCustomerProjection — bağlamak için telefon kanıtı şart.
        // Kayıt akışıyla (ShopperAuthController.Register adım 7) aynı kural;
        // gerekçe WpfCustomerLinkMatcher'da. Aday kimlik anahtarıyla aranır
        // (aynı adımdaki gerekçe; IdentityKey != "" filtreli indeksi kullandırır).
        var platformNorm = req.Platform.Trim().ToLowerInvariant();
        var usernameNorm = req.Username.Trim();
        var identityKey = WpfCustomerProjection.IdentityKeyOf(usernameNorm);
        var candidates = await _db.WpfCustomerProjections
            .Where(p => p.LicenseId == license.Id &&
                        p.Platform == platformNorm &&
                        p.IdentityKey == identityKey && p.IdentityKey != "")
            .ToListAsync(ct);

        // 6a. Takma ad yedeği: takma adın hedefi R olağan adayların ARDINA yedek aday
        // olarak eklenir (listede yoksa), anahtarda asıl kayıt (silinmiş dahil) olsa
        // da; eşitlikte olağan aday kazanır. Kayıt akışıyla aynı kural, gerekçe
        // ShopperAuthController.AliasCandidateAsync'te. İsabetin hedefi okunamasa da
        // aday var sayılır (adım 7a).
        var ordinaryCandidateCount = candidates.Count;
        var alias = await ShopperAuthController.AliasCandidateAsync(
            _db, _aliases, license.Id, platformNorm, identityKey, excludePurged: false, ct);
        if (alias.Target is { } aliasTarget && candidates.All(c => c.Id != aliasTarget.Id))
            candidates.Add(aliasTarget);
        var wpfMatch = WpfCustomerLinkMatcher.FindProven(
            candidates, shopper.Phone, shopper.PhoneVerifiedAt);

        // 7. Insert new link
        var link = new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(),
            ShopperId = shopperId.Value,
            LicenseId = license.Id,
            Platform = platformNorm,
            Username = usernameNorm,
            WpfCustomerId = wpfMatch?.Id,
            JoinedAt = DateTimeOffset.UtcNow,
        };
        _db.ShopperBroadcasterLinks.Add(link);

        // 7a. Auto-projection: if no existing WpfCustomerProjection matched, create one
        // so the broadcaster sees the new shopper in the panel immediately (masaüstüne
        // inmez — gerekçe ShopperAuthController.Register adım 8a).
        //
        // Koşul "eşleşme yok" değil "aday hiç yok": aday varken kanıt gelmediyse
        // yeni satır açmak, gerçek müşterinin kaydını taklit eden bir kopya
        // üretirdi. Bağlantı beklemede kalır (WpfCustomerId = null). Takma adın
        // isabeti de adaydır (adım 6a); isabetin hedefi okunamasa da satır açılmaz.
        // Koşul olağan aday sayısından (yedek eklenmeden önce) ve isabetten okunur.
        //
        // Açılan satır GEÇİCİDİR (CreatedByShopper) — kayıt akışındaki gerekçe
        // (ShopperAuthController.Register adım 8a).
        WpfCustomerProjection? provisional = null;
        if (ordinaryCandidateCount == 0 && !alias.Hit)
        {
            provisional = new WpfCustomerProjection
            {
                Id = Guid.NewGuid(),
                LicenseId = license.Id,
                Platform = platformNorm,
                Username = usernameNorm,
                FullName = shopper.FullName,
                Phone = shopper.Phone,
                Address = shopper.Address,
                CreatedByShopper = true,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            _db.WpfCustomerProjections.Add(provisional);
            link.WpfCustomerId = provisional.Id;
        }

        // 8. SaveChanges — geçici satır eşzamanlı açılan bir asıl kayda (B1)
        // çarparsa kayıt akışıyla aynı çözüm (ShopperAuthController.Register).
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (provisional is not null && CustomerIdentityIndex.IsViolation(ex))
        {
            await ProvisionalProjectionConflict.YieldAsync(_db, provisional, link, shopper, ct);
            _log.LogInformation(
                "Shopper katılması: geçici müşteri kaydı eşzamanlı açılan bir asıl kayda çarptı (lisans {LicenseId}); bağlantı {LinkState}",
                license.Id, link.WpfCustomerId is null ? "beklemede" : "kanıtla bağlandı");
            await _db.SaveChangesAsync(ct);
        }

        // 9. Load all active links → BroadcasterSummary array
        var broadcasters = await _db.ShopperBroadcasterLinks
            .Where(l => l.ShopperId == shopperId && l.LeftAt == null)
            .Select(l => new BroadcasterSummary(l.LicenseId, l.License.Customer.Name, l.Platform, l.Username))
            .ToArrayAsync(ct);

        // 10. Return 200
        return Ok(new JoinResponse(broadcasters));
    }

    // ── GET /api/v1/shopper/broadcasters/{licenseId}/orders ──────────────────

    public sealed record OrderItem(
        Guid Id,
        Guid? SessionId,
        string? SessionTitle,
        string Platform,
        string MessageText,
        string? Code,
        decimal Price,
        DateTimeOffset AddedAt,
        DateTimeOffset? PrintedAt,
        DateTimeOffset? CancelledAt,
        string? CancelReason,
        bool IsShippingFee);

    public sealed record OrdersResponse(OrderItem[] Items, string? NextCursor);

    [HttpGet("{licenseId:guid}/orders")]
    public async Task<IActionResult> GetOrders(
        Guid licenseId,
        [FromQuery] string? cursor,
        [FromQuery] int limit = 50,
        [FromQuery] string? status = null,
        CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 100);

        // 1. Parse shopperId from claims
        var shopperId = User.GetShopperId();
        if (shopperId is null) return Unauthorized();

        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Id == shopperId && s.DeletedAt == null, ct);
        if (shopper is null) return Unauthorized();

        // 2. Verify active link
        var link = await _db.ShopperBroadcasterLinks
            .FirstOrDefaultAsync(l => l.ShopperId == shopperId && l.LicenseId == licenseId && l.LeftAt == null, ct);
        if (link is null)
            return Problem(title: "not-linked", statusCode: 403);

        // 3. No WpfCustomerId → no orders mappable yet
        if (link.WpfCustomerId is null)
            return Ok(new OrdersResponse(Array.Empty<OrderItem>(), null));

        // 4. Convert WpfCustomerId to N-format string to match Order.CustomerId
        var wpfCustomerIdString = link.WpfCustomerId.Value.ToString("N");

        // 5. Build query
        var query = _db.Orders.Where(o => o.LicenseId == licenseId && o.CustomerId == wpfCustomerIdString);

        // 6. Status filter
        query = status?.ToLowerInvariant() switch
        {
            "active" => query.Where(o => o.CancelledAt == null),
            "cancelled" => query.Where(o => o.CancelledAt != null),
            _ => query
        };

        // 7. Parse cursor: composite {AddedAt ticks}|{Id}
        if (TickCursor.TryDecode(cursor, out var cursorTicks, out var cursorId))
        {
            var cursorTs = new DateTimeOffset(cursorTicks, TimeSpan.Zero);
            query = query.Where(o =>
                o.AddedAt < cursorTs ||
                (o.AddedAt == cursorTs && o.Id.CompareTo(cursorId) < 0));
        }

        var rows = await query
            .OrderByDescending(o => o.AddedAt)
            .ThenByDescending(o => o.Id)
            .Take(limit + 1)
            .Select(o => new
            {
                o.Id,
                o.SessionId,
                SessionTitle = o.Session != null ? o.Session.Title : null,
                o.Platform,
                o.MessageText,
                o.Code,
                o.Price,
                o.AddedAt,
                o.PrintedAt,
                o.CancelledAt,
                o.CancelReason,
                o.IsShippingFee,
            })
            .ToListAsync(ct);

        // 8. Build nextCursor if more pages
        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = TickCursor.Encode(last.AddedAt, last.Id);
        }

        var items = rows.Select(r => new OrderItem(
            r.Id,
            r.SessionId,
            r.SessionTitle,
            r.Platform,
            r.MessageText,
            r.Code,
            r.Price,
            r.AddedAt,
            r.PrintedAt,
            r.CancelledAt,
            r.CancelReason,
            r.IsShippingFee)).ToArray();

        return Ok(new OrdersResponse(items, nextCursor));
    }

    // ── GET /api/v1/shopper/broadcasters/{licenseId}/payments ────────────────

    /// <param name="PayerName">Yalnız dekontta dolu; banka satırında boş (<see cref="PaymentSourceView"/>).</param>
    /// <param name="ReferansNo">Yalnız dekontta dolu; banka satırında null: DB'deki iç referans (<c>bank:{txId}:{n}</c>)
    /// shopper'a dönmez.</param>
    /// <param name="Source">Satırın kaynağı: <c>receipt</c> ya da <c>bank</c> (spec 2026-10-10 §10). JSON adı
    /// (<c>source</c>) Shopper'ın sözleşmesidir; eski istemci bu alanı yok sayar.</param>
    public sealed record PaymentItem(
        Guid Id,
        string PayerName,
        decimal Amount,
        DateTimeOffset PaidAt,
        string? ReferansNo,
        string Status,
        string? RejectReason,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ApprovedAt,
        DateTimeOffset? RejectedAt,
        string Source);

    public sealed record PaymentsResponse(PaymentItem[] Items, string? NextCursor);

    /// <summary>
    /// Ödeme kaynağının shopper'a giden kodu ve ödeyen alanlarının (ad, referans) görünürlüğü, tek eşlemeden (spec
    /// 2026-10-10 §10). Gizlilik sunucuda, istemci sürümünden bağımsız sağlanır: banka satırında ad ve iç referans dönmez
    /// (yanlış bir "Evet"te başka bir müşteri gerçek ödeyenin bilgisini görürdü). Kural <see cref="PaymentSource"/>'a
    /// bakar, DB değerine değil; DB'deki referans değişmez (tekil indeks ve geri alma ona dayanır). "Evet"le onaylanan
    /// dekont dekonttur (<see cref="PaymentSource.Receipt"/>): adı ve referansıyla döner. Yeni bir kaynak değeri iki
    /// kararı birlikte ister; eşlenmemiş değer sessizce yanlış kod ya da açık referans üretmez, fırlatır.
    /// </summary>
    public static (string Code, bool ShowsPayerFields) PaymentSourceView(PaymentSource source) => source switch
    {
        PaymentSource.Receipt => ("receipt", true),
        PaymentSource.Bank => ("bank", false),
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Eşlenmemiş ödeme kaynağı."),
    };

    [HttpGet("{licenseId:guid}/payments")]
    public async Task<IActionResult> GetPayments(
        Guid licenseId,
        [FromQuery] string? cursor,
        [FromQuery] int limit = 50,
        [FromQuery] string? status = null,
        CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 100);

        // 1. Parse shopperId from claims
        var shopperId = User.GetShopperId();
        if (shopperId is null) return Unauthorized();

        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Id == shopperId && s.DeletedAt == null, ct);
        if (shopper is null) return Unauthorized();

        // 2. Verify active link
        var link = await _db.ShopperBroadcasterLinks
            .FirstOrDefaultAsync(l => l.ShopperId == shopperId && l.LicenseId == licenseId && l.LeftAt == null, ct);
        if (link is null)
            return Problem(title: "not-linked", statusCode: 403);

        // 3. Build query: only shopper-uploaded payments
        var query = _db.Payments.Where(p => p.LicenseId == licenseId && p.ShopperId == shopperId);

        // 4. Status filter
        query = status?.ToLowerInvariant() switch
        {
            "pending" => query.Where(p => p.Status == PaymentStatus.Pending),
            "approved" => query.Where(p => p.Status == PaymentStatus.Approved),
            "rejected" => query.Where(p => p.Status == PaymentStatus.Rejected),
            _ => query
        };

        // 5. Parse cursor: composite {CreatedAt ticks}|{Id}
        if (TickCursor.TryDecode(cursor, out var cursorTicks, out var cursorId))
        {
            var cursorTs = new DateTimeOffset(cursorTicks, TimeSpan.Zero);
            query = query.Where(p =>
                p.CreatedAt < cursorTs ||
                (p.CreatedAt == cursorTs && p.Id.CompareTo(cursorId) < 0));
        }

        var rows = await query
            .OrderByDescending(p => p.CreatedAt)
            .ThenByDescending(p => p.Id)
            .Take(limit + 1)
            .Select(p => new
            {
                p.Id,
                p.PayerName,
                p.Amount,
                p.PaidAt,
                p.ReferansNo,
                p.Status,
                p.RejectReason,
                p.CreatedAt,
                p.ApprovedAt,
                p.RejectedAt,
                p.Source,
            })
            .ToListAsync(ct);

        // 6. Build nextCursor if more pages
        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = TickCursor.Encode(last.CreatedAt, last.Id);
        }

        // 7. Ödeyen alanları kaynağa göre (PaymentSourceView): banka satırında ad ve iç referans dönmez.
        var items = rows.Select(r =>
        {
            var view = PaymentSourceView(r.Source);
            return new PaymentItem(
                r.Id,
                view.ShowsPayerFields ? r.PayerName : "",
                r.Amount,
                r.PaidAt,
                view.ShowsPayerFields ? r.ReferansNo : null,
                r.Status.ToString().ToLowerInvariant(),
                r.RejectReason,
                r.CreatedAt,
                r.ApprovedAt,
                r.RejectedAt,
                view.Code);
        }).ToArray();

        return Ok(new PaymentsResponse(items, nextCursor));
    }

    // ── POST /api/v1/shopper/broadcasters/{licenseId}/payments ───────────────

    public sealed record SubmitResponse(
        Guid PaymentId,
        string[] FraudFlags,
        string ParserConfidence,
        SubmitParsedMetadata Parsed);

    public sealed record SubmitParsedMetadata(
        string? PayerName,
        decimal? Amount,
        DateTimeOffset? PaidAt,
        string? ReferansNo,
        string? RecipientIban,
        string? RecipientName);

    [HttpPost("{licenseId:guid}/payments")]
    [RequestSizeLimit(6 * 1024 * 1024)]  // 6 MB to allow 5MB PDF + multipart overhead
    public async Task<IActionResult> SubmitPayment(
        Guid licenseId,
        [FromForm] IFormFile? pdf,
        [FromForm] decimal? amount,
        [FromForm] string? payerName,
        [FromForm] DateTimeOffset? paidAt,
        [FromForm] string? referansNo,
        CancellationToken ct)
    {
        // 1. Parse shopperId from claims
        var shopperId = User.GetShopperId();
        if (shopperId is null) return Unauthorized();

        // 2. Load shopper; deleted → 401
        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Id == shopperId && s.DeletedAt == null, ct);
        if (shopper is null) return Unauthorized();

        // 3. Find active link
        var link = await _db.ShopperBroadcasterLinks
            .FirstOrDefaultAsync(l => l.ShopperId == shopperId && l.LicenseId == licenseId && l.LeftAt == null, ct);
        if (link is null)
            return Problem(title: "not-linked", statusCode: 403);

        // 4. PDF presence check
        if (pdf is null || pdf.Length == 0)
            return Problem(title: "missing-pdf", statusCode: 400);

        // 5. Size check (5MB)
        if (pdf.Length > 5 * 1024 * 1024)
            return Problem(title: "payload-too-large", statusCode: 413);

        // 6. Read PDF bytes
        using var ms = new MemoryStream();
        await pdf.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();

        // 7. IP + User-Agent
        var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";
        var userAgent = Request.Headers.UserAgent.ToString();

        // 8. Delegate to submission service
        try
        {
            var result = await _paymentService.SubmitAsync(
                new SubmitInput(shopperId.Value, licenseId, bytes, amount, payerName, paidAt, referansNo, ipAddress, userAgent),
                ct);

            var response = new SubmitResponse(
                result.PaymentId,
                result.FraudFlags,
                result.ParserConfidence,
                new SubmitParsedMetadata(
                    result.ParserResult.PayerName,
                    result.ParserResult.Amount,
                    result.ParserResult.PaidAt is { } pd ? new DateTimeOffset(pd, TimeSpan.Zero) : null,
                    result.ParserResult.ReferansNo,
                    result.ParserResult.RecipientIban,
                    result.ParserResult.RecipientName));

            return StatusCode(201, response);
        }
        catch (SubmitFailureException ex)
        {
            return Problem(title: ex.ErrorCode, statusCode: ex.StatusCode, detail: ex.Message);
        }
    }

    // ── GET /api/v1/shopper/broadcasters/{licenseId}/data-controller ─────────

    /// <param name="Profile">Bağlı yayıncının veri sorumlusu bilgileri; girilmediyse null. JSON adı (<c>profile</c>) Shopper'ın
    /// sözleşmesidir.</param>
    public sealed record DataControllerResponse(DataControllerView? Profile);

    /// <summary>Bağlı yayıncının veri sorumlusu bilgileri (KVKK K-3, dekont ve Profil ekranı). Bağlı değilse 403 not-linked
    /// (Shopper "bilgi yok" okur).</summary>
    [HttpGet("{licenseId:guid}/data-controller")]
    public async Task<IActionResult> GetDataController(Guid licenseId, CancellationToken ct)
    {
        var shopperId = User.GetShopperId();
        if (shopperId is null) return Unauthorized();
        if (!await _db.Shoppers.AnyAsync(s => s.Id == shopperId && s.DeletedAt == null, ct)) return Unauthorized();
        if (!await _db.ShopperBroadcasterLinks.AnyAsync(l => l.ShopperId == shopperId && l.LicenseId == licenseId && l.LeftAt == null, ct))
            return Problem(title: "not-linked", statusCode: 403);
        var customerId = await _db.Licenses.Where(l => l.Id == licenseId).Select(l => l.CustomerId).FirstAsync(ct);
        return Ok(new DataControllerResponse(await DataControllerProfiles.ReadAsync(_db, customerId, ct)));
    }

    // ── DELETE /api/v1/shopper/broadcasters/{licenseId} ───────────────────────

    [HttpDelete("{licenseId:guid}")]
    public async Task<IActionResult> Leave(Guid licenseId, CancellationToken ct)
    {
        // 1. Parse shopperId from claims
        var shopperId = User.GetShopperId();
        if (shopperId is null) return Unauthorized();

        // 2. Load shopper
        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Id == shopperId && s.DeletedAt == null, ct);
        if (shopper is null) return Unauthorized();

        // 3. Find active link
        var link = await _db.ShopperBroadcasterLinks
            .FirstOrDefaultAsync(l => l.ShopperId == shopperId && l.LicenseId == licenseId && l.LeftAt == null, ct);
        if (link is null)
            return Problem(title: "not-linked", statusCode: 404);

        // 4. Soft leave
        link.LeftAt = DateTimeOffset.UtcNow;

        // 5. SaveChanges
        await _db.SaveChangesAsync(ct);

        // 6. Return 204
        return NoContent();
    }
}
