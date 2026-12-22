using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.Shoppers;

namespace OrderDeck.LicenseServer.Controllers.Shopper;

/// <summary>
/// Shopper kendi profil + bağlı yayıncılar yönetimi. Tüm endpoint'ler
/// Bearer-Shopper gerektirir.
/// </summary>
[ApiController]
[Authorize(AuthenticationSchemes = "Bearer-Shopper")]
[Route("api/v1/shopper/me")]
public sealed class ShopperMeController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly Services.Iys.IysConsentCollector _iys;
    private readonly Services.Privacy.TcknProtector _tckn;

    public ShopperMeController(
        LicenseDbContext db, Services.Iys.IysConsentCollector iys, Services.Privacy.TcknProtector tckn)
    {
        _db = db;
        _iys = iys;
        _tckn = tckn;
    }

    public sealed record NotificationPrefs(bool Broadcast, bool Orders, bool Payments);

    public sealed record MeResponse(
        Guid Id,
        string FullName,
        string Phone,
        string Address,
        string? Email,
        string? Tc,
        NotificationPrefs NotificationPrefs,
        bool SmsConsent,
        BroadcasterSummary[] Broadcasters,
        bool PhoneVerified);

    public sealed record PatchMeRequest(
        string? FullName,
        string? Address,
        string? Email,
        string? Tc,
        NotificationPrefs? NotificationPrefs,
        bool? SmsConsent);

    // ── GET /api/v1/shopper/me ────────────────────────────────────────────────

    [HttpGet]
    public async Task<IActionResult> GetMe(CancellationToken ct)
    {
        var shopperId = User.GetShopperId();
        if (shopperId is null) return Unauthorized();

        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Id == shopperId && s.DeletedAt == null, ct);
        if (shopper is null) return Unauthorized();

        var broadcasters = await _db.ShopperBroadcasterLinks
            .Where(l => l.ShopperId == shopperId && l.LeftAt == null)
            .Select(l => new BroadcasterSummary(l.LicenseId, l.License.Customer.Name, l.Platform, l.Username))
            .ToArrayAsync(ct);

        return Ok(new MeResponse(
            shopper.Id, shopper.FullName, shopper.Phone, shopper.Address,
            shopper.Email, _tckn.Unprotect(shopper.TcProtected),
            new NotificationPrefs(
                shopper.NotificationsEnabledBroadcast,
                shopper.NotificationsEnabledOrders,
                shopper.NotificationsEnabledPayments),
            shopper.SmsConsent,
            broadcasters,
            shopper.PhoneVerifiedAt is not null));
    }

    // ── PATCH /api/v1/shopper/me ──────────────────────────────────────────────

    [HttpPatch]
    public async Task<IActionResult> PatchMe([FromBody] PatchMeRequest req, CancellationToken ct)
    {
        var shopperId = User.GetShopperId();
        if (shopperId is null) return Unauthorized();

        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Id == shopperId && s.DeletedAt == null, ct);
        if (shopper is null) return Unauthorized();

        if (!ModelState.IsValid) return ValidationProblem(ModelState);

        if (req.FullName is not null)
        {
            var name = req.FullName.Trim();
            if (name.Length < 1 || name.Length > 200)
                return Problem(title: "invalid-name", statusCode: 400);
            shopper.FullName = name;
        }

        if (req.Address is not null)
        {
            var address = req.Address.Trim();
            if (address.Length < 1 || address.Length > 500)
                return Problem(title: "invalid-address", statusCode: 400);
            shopper.Address = address;
        }

        if (req.Email is not null)
        {
            var email = req.Email.Trim().ToLowerInvariant();
            if (!System.Text.RegularExpressions.Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
                return Problem(title: "invalid-email", statusCode: 400);
            shopper.Email = email;
        }

        if (req.Tc is not null)
        {
            if (!IsValidTckn(req.Tc))
                return Problem(title: "invalid-tc", statusCode: 400);
            // Daralt adımı (2. sürüm/PR-0b): yazma artık ŞİFRELİ (bkz.
            // Unprotect çağrıları yukarıda/aşağıda — okuma değişmedi).
            // TcknBackfillJob var olan düz metin satırları arka planda
            // şifreler. Bkz. TcknProtector sınıf dokümanı (rollback tablosu
            // dahil).
            shopper.TcProtected = _tckn.Protect(req.Tc);
        }

        if (req.NotificationPrefs is not null)
        {
            shopper.NotificationsEnabledBroadcast = req.NotificationPrefs.Broadcast;
            shopper.NotificationsEnabledOrders = req.NotificationPrefs.Orders;
            shopper.NotificationsEnabledPayments = req.NotificationPrefs.Payments;
        }

        // Onay kutusu tek boolean, ama shopper birden fazla yayıncıya bağlı
        // olabiliyor (ShopperBroadcasterLink) ve İYS onayı MARKA başına tutuluyor.
        // Bu yüzden iki yön simetrik DEĞİL:
        //
        //  - GERİ ÇEKME: kişinin açık eylemi → bağlı TÜM markalara RET gider.
        //    Aşırı geniş olması bilinçli; 6563'te fazla susmak hatadır, fazla
        //    susturmak değil.
        //  - ONAY VERME: burada YAPILMAZ. Profildeki tek kutu "hangi yayıncıya
        //    izin veriyorum" sorusunu cevaplayamaz; onay yalnız toplama
        //    noktasında (kayıt formu / kayıt akışı) alınır.
        //
        // Geri çekme boolean'ın DEĞİŞMESİNE de bağlanamaz: kişi profil kutusu
        // kapalıyken B'nin formundan onay vermiş olabilir. O durumda değer
        // zaten false'tur, "değişmedi" denip geçilirse RET hiç üretilmez.
        if (req.SmsConsent is false)
        {
            await RevokeSmsConsentAsync(shopper, DateTimeOffset.UtcNow, ct);
        }
        else if (req.SmsConsent is true && !shopper.SmsConsent)
        {
            // §5.2b — onay profilden VERİLEMEZ; yalnız toplama noktasında alınır.
            // true→true no-op koşula takılmaz: idempotent isteği reddetmek istemcileri kırar.
            return Problem(
                title: "sms-consent-profile-enable-rejected",
                detail: "SMS izni profilden açılamaz; izin yalnız kayıt sırasında "
                      + "veya yayıncının kayıt formundan verilebilir.",
                statusCode: 400);
        }

        shopper.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Shopper jetonlarından biri çakıştı (DeletedAt — R10-S02,
            // LastResetCodeIssuedAt — R10-S03). Gerçekten silinmişse istek
            // reddedilir: reload edip tekrar denemek purge'ün temizlediği
            // kişisel veriyi geri doldururdu — KVKK açısından tam olarak
            // yasak olan şey. Silinme DIŞI çakışmada (örn. eşzamanlı OTP
            // üretimi) helper jetonları tazeleyip kaydı tamamlar.
            if (await ShopperSaveConflict.DeletedWonAsync(_db, ex, ct))
                return Problem(
                    title: "profile-conflict",
                    detail: "Hesap bu istek sürerken silindi; profil güncellenmedi.",
                    statusCode: StatusCodes.Status409Conflict);
        }

        var broadcasters = await _db.ShopperBroadcasterLinks
            .Where(l => l.ShopperId == shopperId && l.LeftAt == null)
            .Select(l => new BroadcasterSummary(l.LicenseId, l.License.Customer.Name, l.Platform, l.Username))
            .ToArrayAsync(ct);

        return Ok(new MeResponse(
            shopper.Id, shopper.FullName, shopper.Phone, shopper.Address,
            shopper.Email, _tckn.Unprotect(shopper.TcProtected),
            new NotificationPrefs(
                shopper.NotificationsEnabledBroadcast,
                shopper.NotificationsEnabledOrders,
                shopper.NotificationsEnabledPayments),
            shopper.SmsConsent,
            broadcasters,
            shopper.PhoneVerifiedAt is not null));
    }

    // ── GET /api/v1/shopper/me/broadcasters ──────────────────────────────────

    public sealed record BroadcastersResponse(BroadcasterSummary[] Broadcasters);

    [HttpGet("broadcasters")]
    public async Task<IActionResult> GetBroadcasters(CancellationToken ct)
    {
        var shopperId = User.GetShopperId();
        if (shopperId is null) return Unauthorized();

        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Id == shopperId && s.DeletedAt == null, ct);
        if (shopper is null) return Unauthorized();

        var broadcasters = await _db.ShopperBroadcasterLinks
            .Where(l => l.ShopperId == shopperId && l.LeftAt == null)
            .Select(l => new BroadcasterSummary(l.LicenseId, l.License.Customer.Name, l.Platform, l.Username))
            .ToArrayAsync(ct);

        return Ok(new BroadcastersResponse(broadcasters));
    }

    // ── DELETE /api/v1/shopper/me ─────────────────────────────────────────────

    [HttpDelete]
    public async Task<IActionResult> DeleteMe(CancellationToken ct)
    {
        var shopperId = User.GetShopperId();
        if (shopperId is null) return Unauthorized();

        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Id == shopperId && s.DeletedAt == null, ct);
        if (shopper is null) return Unauthorized();

        var now = DateTimeOffset.UtcNow;

        shopper.DeletedAt = now;
        shopper.UpdatedAt = now;

        // Hesabı silen kişi ticari SMS almamalı. Toplu SMS kitlesi markanın İYS
        // onaylarından çözülüyor; DeletedAt/LeftAt orada görünmez ve purge
        // telefonu boşalttıktan sonra hiçbir eleme kalmaz. Bu yüzden silme,
        // profilden izin kapatmayla aynı yoldan bağlı TÜM markalara RET yazar.
        // Bağlantılar aşağıda kapatılmadan ÖNCE: RET hedefleri aktif bağlardan
        // çözülüyor.
        await RevokeSmsConsentAsync(shopper, now, ct);

        // Silme talebini kuyruğa al. Kişisel veri burada SİLİNMİYOR — hesap
        // erişime kapanıyor, veriyi admin panelinden bir insan siliyor
        // (ShopperPurgeService). Talebin kaydı KVKK kanıtı: ne zaman geldi,
        // ne zaman karşılandı.
        //
        // Zaten bekleyen talep varsa ikincisini açmıyoruz; kullanıcının
        // butona iki kez basması admin listesinde iki iş üretmemeli.
        var alreadyPending = await _db.ShopperDeletionRequests
            .AnyAsync(r => r.ShopperId == shopper.Id && r.HandledAt == null, ct);
        if (!alreadyPending)
        {
            _db.ShopperDeletionRequests.Add(new Domain.ShopperDeletionRequest
            {
                Id = Guid.NewGuid(),
                ShopperId = shopper.Id,
                PhoneAtRequest = shopper.Phone,
                RequestedAt = now,
            });
        }

        // Revoke all active refresh tokens
        var refreshTokens = await _db.ShopperRefreshTokens
            .Where(t => t.ShopperId == shopperId && t.RevokedAt == null)
            .ToListAsync(ct);
        foreach (var token in refreshTokens)
            token.RevokedAt = now;

        // Leave all active broadcaster links
        var activeLinks = await _db.ShopperBroadcasterLinks
            .Where(l => l.ShopperId == shopperId && l.LeftAt == null)
            .ToListAsync(ct);
        foreach (var link in activeLinks)
            link.LeftAt = now;

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Jeton çakışması iki AYRI anlam taşır ve ayrıştırmak zorunlu:
            // - Hesap zaten silinmiş (çift tıklama / eşzamanlı purge):
            //   amaç gerçekleşmiş — idempotent 204. Jeton çift tıklamanın
            //   iki silme talebi üretmesini de engeller (kaybeden kaydın
            //   TAMAMI geri alınır).
            // - Çapraz jeton (örn. eşzamanlı OTP üretimi): burada 204'e
            //   kestirmeden gitmek YALAN olurdu — hesap açık kalır, KVKK
            //   silme talebi hiç açılmazdı. Helper kaydı yeniden dener;
            //   dönüşte silme gerçekten işlenmiştir.
            _ = await ShopperSaveConflict.DeletedWonAsync(_db, ex, ct);
        }

        return NoContent();
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    /// <summary>
    /// SMS iznini geri çeker: kutuyu kapatır ve aktif bağlı TÜM markalara İYS
    /// RET yazar (gerekçe PatchMe'deki §5.2 notunda). SaveChanges çağırmaz;
    /// RET satırları çağıranın kaydıyla birlikte yazılır.
    /// </summary>
    private async Task RevokeSmsConsentAsync(
        Domain.Shopper shopper, DateTimeOffset revokedAt, CancellationToken ct)
    {
        if (shopper.SmsConsent)
        {
            shopper.SmsConsent = false;
            shopper.SmsConsentRevokedAt = revokedAt;
        }

        var linkedLicenseIds = await _db.ShopperBroadcasterLinks
            .Where(l => l.ShopperId == shopper.Id && l.LeftAt == null)
            .Select(l => l.LicenseId)
            .ToListAsync(ct);

        foreach (var licenseId in linkedLicenseIds)
        {
            await _iys.RecordAsync(
                licenseId, shopper.Phone, consented: false, occurredAt: revokedAt,
                sourceTable: "Shopper", sourceId: shopper.Id,
                ip: HttpContext.Connection.RemoteIpAddress?.ToString(),
                userAgent: Request.Headers.UserAgent.ToString(), ct: ct);
        }
    }

    private static bool IsValidTckn(string tc)
    {
        if (tc.Length != 11) return false;
        if (!tc.All(char.IsDigit)) return false;
        if (tc[0] == '0') return false;

        var digits = tc.Select(c => c - '0').ToArray();
        // 10th digit check: ((sum of 1,3,5,7,9 * 7) - (sum of 2,4,6,8)) mod 10
        var oddSum = digits[0] + digits[2] + digits[4] + digits[6] + digits[8];
        var evenSum = digits[1] + digits[3] + digits[5] + digits[7];
        var d10 = ((oddSum * 7) - evenSum) % 10;
        if (d10 < 0) d10 += 10;
        if (d10 != digits[9]) return false;
        // 11th digit check: sum of first 10 mod 10
        var sumFirst10 = digits.Take(10).Sum();
        if ((sumFirst10 % 10) != digits[10]) return false;
        return true;
    }
}
