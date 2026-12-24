using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.ShopperLinking;
using OrderDeck.LicenseServer.Services.Shoppers;

namespace OrderDeck.LicenseServer.Controllers.Shopper;

// ── DTOs ──────────────────────────────────────────────────────────────────────

public sealed record BroadcasterSummary(Guid LicenseId, string DisplayName, string Platform, string Username);

public sealed record AuthResponse(
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt,
    Guid ShopperId,
    BroadcasterSummary[] Broadcasters,
    bool PhoneVerified);

public sealed record RefreshResponse(
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt);

// ── Controller ────────────────────────────────────────────────────────────────

/// <summary>
/// Shopper (müşteri app) kimlik doğrulama endpointleri.
/// Register + Login anonim (AllowAnonymous); Refresh de anonim çünkü
/// access token gerekmez.
///
/// <para><b>Her uç rate limit'li.</b> Buradaki uçların çoğu anonim ve mobil
/// uygulamanın internete açık tek kapısı; operatör tarafındaki
/// <c>AuthController</c> baştan beri limitliyken bu taraf limitsizdi.
/// Politikalar Program.cs'te tanımlı: <c>auth-register</c> / <c>auth-login</c> /
/// <c>auth-refresh</c> operatör tarafıyla ORTAK (aynı saldırı, aynı bütçe),
/// parola akışları ve tırmandırma ucu ise gerekçeleri politika tanımlarında
/// yazılı ayrı kovalar kullanıyor.</para>
///
/// <para>Limitler IP'ye göre bölünüyor; bunun anlamlı olması Caddy'nin
/// arkasında <c>UseForwardedHeaders</c>'a bağlı (bkz.
/// <c>Program.CreateForwardedHeadersOptions</c>) — o kaldırılırsa buradaki
/// bütün politikalar sessizce tek kovaya çöker.</para>
/// </summary>
[ApiController]
[Authorize(AuthenticationSchemes = "Bearer-Shopper")]
[Route("api/v1/shopper/auth")]
public sealed class ShopperAuthController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly PasswordHasher _passwordHasher;
    private readonly JwtTokenService _jwt;
    private readonly ShopperRefreshTokenService _refresh;
    private readonly Services.Push.INotificationSender _push;
    private readonly PasswordResetCodeService _resetCodes;
    private readonly Services.Sms.ISmsSender _sms;
    private readonly Services.Iys.IysConsentCollector _iys;
    private readonly Services.Privacy.TcknProtector _tckn;
    private readonly UsernameAliasReader _aliases;
    private readonly ILogger<ShopperAuthController> _log;

    public ShopperAuthController(
        LicenseDbContext db,
        PasswordHasher passwordHasher,
        JwtTokenService jwt,
        ShopperRefreshTokenService refresh,
        Services.Push.INotificationSender push,
        PasswordResetCodeService resetCodes,
        Services.Sms.ISmsSender sms,
        Services.Iys.IysConsentCollector iys,
        Services.Privacy.TcknProtector tckn,
        UsernameAliasReader aliases,
        ILogger<ShopperAuthController> log)
    {
        _db = db;
        _passwordHasher = passwordHasher;
        _jwt = jwt;
        _refresh = refresh;
        _push = push;
        _resetCodes = resetCodes;
        _sms = sms;
        _iys = iys;
        _tckn = tckn;
        _aliases = aliases;
        _log = log;
    }

    // ── Register ──────────────────────────────────────────────────────────────

    public sealed record RegisterRequest(
        string BroadcasterCode,
        string FullName,
        string Phone,
        string Password,
        string Address,
        string Platform,
        string Username,
        string? Email,
        string? Tc,
        // Ticari/kampanya SMS izni. Opt-in: gönderilmezse izin YOK (false).
        // İzin yalnızca kayıt ekranındaki açık onay kutusundan true gelir.
        bool SmsConsent = false);

    [AllowAnonymous]
    [HttpPost("register")]
    [EnableRateLimiting("auth-register")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest req, CancellationToken ct)
    {
        // 1. Basic field validation
        if (string.IsNullOrWhiteSpace(req.BroadcasterCode) ||
            string.IsNullOrWhiteSpace(req.FullName) ||
            string.IsNullOrWhiteSpace(req.Phone) ||
            string.IsNullOrWhiteSpace(req.Password) ||
            string.IsNullOrWhiteSpace(req.Address) ||
            string.IsNullOrWhiteSpace(req.Platform) ||
            string.IsNullOrWhiteSpace(req.Username))
            return Problem(title: "missing-fields", statusCode: 400);

        // 2. Phone normalization
        if (!PhoneNormalizer.TryNormalize(req.Phone, out var phone))
            return Problem(title: "invalid-phone", statusCode: 400);

        // 3. Password strength
        if (req.Password.Length < 8)
            return Problem(title: "weak-password", statusCode: 400);

        // 3b. TC normalize + sınır. Kolon şifreli metni sığdıracak kadar
        // büyük (512). 2. sürümden (PR-0b) itibaren yazma ŞİFRELİ: Protect
        // her girdiyi (CfDJ8 önekli görünse bile) HER ZAMAN şifreler, bu
        // yüzden aşağıdaki sınırlar artık ÇÖZME KÂHİNİ'nin (decryption
        // oracle) TEK savunması değil — yapıştırılmış bir şifreli yük asla
        // olduğu gibi saklanıp sonra çözülmüyor, kâhin riski yazma tarafında
        // kapalı. Tam checksum doğrulaması hâlâ YOK; 11 hane sınırı
        // TİTİZLİK değil GÜVENLİK sınırıdır, ama artık EK bir savunma
        // katmanı (bkz. TcknProtector sınıf dokümanı). CfDJ8 önekiyle
        // başlayan girdi hâlâ UZUNLUĞUNDAN BAĞIMSIZ reddedilir (ikinci koşul).
        //
        // Dört somut davranış değişikliği (PR-0a'da, hâlâ geçerli): (1) trim
        // sonrası >11 hane artık 400 invalid-tc döner — eskiden DB kırpma
        // hatasıyla 500 veriyordu; var olan telefon dalında Tc hiç
        // yazılmadığı için sessizce YOK SAYILIYORDU, şimdi o dalda da
        // reddediliyor. (2) Baştan/sondan boşluklu ama trim sonrası ≤11
        // haneye inen değer artık BAŞARIYLA kaydediliyor — eskiden ham
        // uzunluk 11'i aşarsa aynı DB kırpma hatasıyla 500 veriyordu. (3)
        // Yalnız boşluktan oluşan değer artık NULL saklanıyor — eskiden
        // olduğu gibi (boşluk dizesi) saklanıyordu. (4) CfDJ8 önekiyle
        // başlayan değer artık 400 invalid-tc döner. Mobil uygulama
        // (OnboardingFormScreen.tsx) checksum'suz ^\d{11}$ doğrular ve
        // tc.trim() || undefined gönderir; girdi de istemcide 11 haneye
        // kırpılıyor (yalnız rakam) — yani gerçek uygulama kullanıcıları bu
        // dört değişiklikten hiçbirinden etkilenmez.
        var tc = Services.IntakeForm.TcknValidator.Normalize(req.Tc);
        if (tc is not null && (tc.Length > 11 || !Services.Privacy.TcknProtector.IsLegacyPlaintext(tc)))
            return Problem(title: "invalid-tc", statusCode: 400);

        // 4. Lookup license by broadcaster code (lowercase)
        var normalizedCode = req.BroadcasterCode.Trim().ToLowerInvariant();
        var license = await _db.Licenses
            .Include(l => l.Customer)
            .Where(l => l.ShopperCode == normalizedCode)
            .FirstOrDefaultAsync(ct);
        if (license is null)
            return Problem(title: "invalid-code", statusCode: 404);

        // 5. Find or create Shopper by phone
        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Phone == phone, ct);

        if (shopper is not null)
        {
            // Silme talebi bekleyen hesap yeniden kullanılamaz. Bu dal
            // olmasaydı kayıt akışı DeletedAt'i dolu satırı geri verir,
            // kişi "kayıt oldum" sanır ama diğer tüm endpoint'ler onu
            // reddederdi. Talep işlendikten sonra telefon boşaldığı için
            // aynı numarayla sıfırdan kayıt zaten mümkün.
            if (shopper.DeletedAt is not null)
                return Problem(title: "deletion-pending", statusCode: 409,
                    detail: "Bu numara için bekleyen bir hesap silme talebi var.");

            // Phone already exists — verify password
            if (!_passwordHasher.Verify(shopper.PasswordHash, req.Password))
                return Problem(title: "phone-already-used", statusCode: 401);
            // Correct password → reuse shopper
        }
        else
        {
            // Create new Shopper
            var now = DateTimeOffset.UtcNow;
            shopper = new Domain.Shopper
            {
                Id = Guid.NewGuid(),
                FullName = req.FullName,
                Phone = phone!,
                PasswordHash = _passwordHasher.Hash(req.Password),
                Address = req.Address,
                Email = req.Email,
                // Daralt adımı (2. sürüm/PR-0b): yazma artık ŞİFRELİ.
                // TcknBackfillJob var olan düz metin satırları arka planda
                // şifreler; okuma (Unprotect) hâlâ her iki biçimi de çözüyor.
                // Bkz. TcknProtector sınıf dokümanı (rollback tablosu dahil).
                TcProtected = _tckn.Protect(tc),
                CreatedAt = now,
                UpdatedAt = now,
            };
            _db.Shoppers.Add(shopper);
        }

        // 6. Check if an active ShopperBroadcasterLink already exists
        var existingLink = await _db.ShopperBroadcasterLinks
            .FirstOrDefaultAsync(l => l.ShopperId == shopper.Id && l.LicenseId == license.Id && l.LeftAt == null, ct);
        if (existingLink is not null)
            return Problem(title: "already-linked", statusCode: 409);

        // 6a. Kayıt anındaki SMS onayı — HER İKİ dal için (§5.2b): İYS onayı MARKA
        // başına tutulur; kişi mevcut bir shopper olsa ve boolean zaten true olsa
        // bile BU yayıncının markasına ayrıca kayıt düşülmeli. İşaretsizse çağrılmaz
        // (sessizlik ret değil).
        if (req.SmsConsent)
        {
            var consentAt = DateTimeOffset.UtcNow;
            if (!shopper.SmsConsent)
            {
                shopper.SmsConsent = true;
                shopper.SmsConsentAt = consentAt;
                shopper.SmsConsentSource = "register";
                shopper.UpdatedAt = consentAt;
            }
            await _iys.RecordAsync(
                license.Id, shopper.Phone, consented: true, occurredAt: consentAt,
                sourceTable: "Shopper", sourceId: shopper.Id,
                ip: HttpContext.Connection.RemoteIpAddress?.ToString(),
                userAgent: Request.Headers.UserAgent.ToString(), ct: ct);
        }

        // 7. Match WpfCustomerProjection by (LicenseId, Platform, kimlik anahtarı) —
        // ama bağlamak için telefon kanıtı şart. Kullanıcı adı yayın sohbetinde
        // herkese açık olduğu için tek başına sahiplik kanıtı değil; gerekçe
        // WpfCustomerLinkMatcher'da.
        //
        // Aday KİMLİK ANAHTARIYLA aranır (A5c), tam kullanıcı adıyla değil:
        // "irem" kaydı varken "İrem" ile kayıt (CI_AS'de bile N'İrem' ≠
        // N'irem') adayı kaçırır, aynı kimliğe ikinci bir asıl kayıt açardı —
        // Bölüm B'nin tekil indeksiyle kayıt 500'e düşerdi. IdentityKey BIN2:
        // birebir karşılaştırma. IdentityKey != "": anahtar zaten boş değil
        // (kullanıcı adı doğrulandı); sabit koşul sorguyu filtreli kimlik
        // indeksinin koşuluna bağlar (CustomerIdentityIndex).
        var platformNorm = req.Platform.Trim().ToLowerInvariant();
        var usernameNorm = req.Username.Trim();
        var identityKey = WpfCustomerProjection.IdentityKeyOf(usernameNorm);
        var candidates = await _db.WpfCustomerProjections
            .Where(p => p.LicenseId == license.Id &&
                        p.Platform == platformNorm &&
                        p.IdentityKey == identityKey && p.IdentityKey != "")
            .ToListAsync(ct);

        // 7a. Takma ad yedeği (yazım düzeltmesi): yazım düzeltilmiş bir eski yazım
        // olabilir; takma adın hedefi R olağan adayların ARDINA yedek aday olarak
        // eklenir (listede yoksa). Takma ad her zaman sorulur, anahtarda asıl kayıt
        // (eski yazımla açılmış gerçek öbür hesap, silinmiş dahil) olsa da. Bağ yine
        // yalnız telefon kanıtıyla kurulur; FindProven ilk kanıtlananı döner, eşitlikte
        // olağan aday kazanır. Kural ve gerekçe AliasCandidateAsync'te. İsabetin hedefi
        // okunamasa da aday var sayılır (adım 8a).
        var ordinaryCandidateCount = candidates.Count;
        var alias = await AliasCandidateAsync(
            _db, _aliases, license.Id, platformNorm, identityKey, excludePurged: false, ct);
        if (alias.Target is { } aliasTarget && candidates.All(c => c.Id != aliasTarget.Id))
            candidates.Add(aliasTarget);
        var wpfMatch = WpfCustomerLinkMatcher.FindProven(
            candidates, shopper.Phone, shopper.PhoneVerifiedAt);

        // 8. Insert link
        var link = new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            LicenseId = license.Id,
            Platform = platformNorm,
            Username = usernameNorm,
            WpfCustomerId = wpfMatch?.Id,
            JoinedAt = DateTimeOffset.UtcNow,
        };
        _db.ShopperBroadcasterLinks.Add(link);

        // 8a. Auto-projection: if no existing WpfCustomerProjection matched, create one
        // so the broadcaster sees the new shopper in the panel immediately (without
        // waiting for a WPF → server customer sync). Masaüstüne İNMEZ: eski `since`
        // ucu geçici satırı vermez, yeni masaüstü de yerelde açmaz — kişi, yayıncının
        // bilgisayarı onu sohbette görünce belirir (LicensesWpfCustomersPullController.Since).
        //
        // Koşul "eşleşme yok" değil "aday hiç yok": aday varken kanıt gelmediyse
        // yeni satır AÇILMAZ. Açsaydık yayıncının müşteri listesinde aynı
        // (platform, kullanıcı adı) için ikinci bir kayıt belirir, üstelik
        // kanıtlanmamış kişinin bilgileriyle — gerçek müşterinin kaydını taklit
        // eden bir kopya. Bağlantı beklemede kalır (WpfCustomerId = null).
        // Takma adın isabeti de adaydır (adım 7a): düzeltilmiş yanlış yazım
        // geçici satır olarak geri doğmaz. Takma adın isabeti hedefi okunamasa
        // da (aradaki birleştirmeyle kopyaya döndü ve yeniden çözümde de asıl
        // kayda varılamadı) aday sayılır: geçici satır açılmaz, bağ beklemede.
        // Koşul olağan aday sayısından (yedek eklenmeden önce) ve isabetten
        // okunur: satır yalnız olağan aday hiç yokken ve isabet de yokken açılır.
        //
        // Açılan satır GEÇİCİDİR (CreatedByShopper): ad/telefon/adres kişinin
        // kendi beyanı, bağlantı kanıtsız. Yayıncının yazımı bu kaydı gerçek
        // müşterinin kaydıyla buluşturduğunda bağlantı telefona karşı yeniden
        // kanıt ister (LicensesWpfCustomersSyncController).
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

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (provisional is not null && CustomerIdentityIndex.IsViolation(ex))
        {
            // Aday yokken açılan geçici satır, okuma ile kayıt arasında aynı
            // kimliği açan yayıncı gönderimine ya da başka bir shopper'a çarptı
            // (B1). Satır bırakılır, bağlantı aradaki asıl kayda kanıtla bağlanır
            // ya da beklemede kalır; kayıt bütünüyle yeniden yazılır.
            await ProvisionalProjectionConflict.YieldAsync(_db, provisional, link, shopper, ct);
            _log.LogInformation(
                "Shopper kaydı: geçici müşteri kaydı eşzamanlı açılan bir asıl kayda çarptı (lisans {LicenseId}); bağlantı {LinkState}",
                license.Id, link.WpfCustomerId is null ? "beklemede" : "kanıtla bağlandı");
            await _db.SaveChangesAsync(ct);
        }

        // 9. & 10. Issue tokens
        var (accessToken, accessExpiresAt) = _jwt.IssueShopperToken(
            shopper.Id, phone!, shopper.AuthVersion);
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var (refreshRaw, refreshExpiresAt) = await _refresh.IssueAsync(
            shopper.Id, shopper.AuthVersion, ip, ct);

        // 11. Load all active links for the shopper
        var broadcasters = await BuildBroadcastersAsync(shopper.Id, ct);

        // 12. Return 201
        return StatusCode(201, new AuthResponse(
            accessToken, accessExpiresAt,
            refreshRaw, refreshExpiresAt,
            shopper.Id,
            broadcasters,
            shopper.PhoneVerifiedAt is not null));
    }

    // ── Login ─────────────────────────────────────────────────────────────────

    public sealed record LoginRequest(string Phone, string Password);

    [AllowAnonymous]
    [HttpPost("login")]
    [EnableRateLimiting("auth-login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest req, CancellationToken ct)
    {
        // 1. Phone normalization
        if (!PhoneNormalizer.TryNormalize(req.Phone, out var phone))
            return Problem(title: "invalid-phone", statusCode: 400);

        // 2. Find shopper
        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Phone == phone, ct);
        if (shopper is null || shopper.DeletedAt is not null)
            return Problem(title: "invalid-credentials", statusCode: 401);

        // 3. Verify password
        if (!_passwordHasher.Verify(shopper.PasswordHash, req.Password))
            return Problem(title: "invalid-credentials", statusCode: 401);

        // 4. Issue tokens
        var (accessToken, accessExpiresAt) = _jwt.IssueShopperToken(
            shopper.Id, phone!, shopper.AuthVersion);
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var (refreshRaw, refreshExpiresAt) = await _refresh.IssueAsync(
            shopper.Id, shopper.AuthVersion, ip, ct);

        // 5. Load active links
        var broadcasters = await BuildBroadcastersAsync(shopper.Id, ct);

        // 6. Return 200
        return Ok(new AuthResponse(
            accessToken, accessExpiresAt,
            refreshRaw, refreshExpiresAt,
            shopper.Id,
            broadcasters,
            shopper.PhoneVerifiedAt is not null));
    }

    // ── Refresh ───────────────────────────────────────────────────────────────

    public sealed record RefreshRequest(string RefreshToken);

    [AllowAnonymous]
    [HttpPost("refresh")]
    [EnableRateLimiting("auth-refresh")]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest req, CancellationToken ct)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();

        // 1. Rotate token
        var rotated = await _refresh.RotateAsync(req.RefreshToken ?? string.Empty, ip, ct);
        if (rotated is null)
            return Problem(title: "invalid-refresh-token", statusCode: 401);

        var (shopperId, authVersion, newRefreshRaw, newRefreshExpiresAt) = rotated.Value;

        // 2. Get shopper (verify not deleted)
        var shopper = await _db.Shoppers.FirstOrDefaultAsync(s => s.Id == shopperId, ct);
        if (shopper is null || shopper.DeletedAt is not null)
            return Problem(title: "invalid-refresh-token", statusCode: 401);

        // 3. Issue new access token
        //
        // Nesil ROTASYONUN doğruladığı değerdir, yukarıdaki satırın o anki hâli
        // DEĞİL: rotasyon commit'i ile bu okuma arasına bir parola değişikliği
        // girebilir. Satırdan okunsaydı, parola değişikliğinin kapatması gereken
        // oturum YENİ nesle ait — yani OnTokenValidated'ın kabul edeceği — bir
        // access token alır ve hesap ömrü boyunca (≤15 dk) açık kalırdı. Doğru
        // nesille damgalanan token ilk istekte reddedilir.
        var (newAccessToken, newAccessExpiresAt) = _jwt.IssueShopperToken(
            shopper.Id, shopper.Phone, authVersion);

        // 4. Return 200 with RefreshResponse
        return Ok(new RefreshResponse(
            newAccessToken, newAccessExpiresAt,
            newRefreshRaw, newRefreshExpiresAt));
    }

    // ── Phone verification ───────────────────────────────────────────────────

    public sealed record ConfirmPhoneVerificationRequest(string Code);

    [HttpPost("phone-verification/request")]
    [EnableRateLimiting("shopper-password")]
    public async Task<IActionResult> RequestPhoneVerification(CancellationToken ct)
    {
        var shopperId = User.GetShopperId();
        if (shopperId is null)
            return Unauthorized();

        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Id == shopperId && s.DeletedAt == null, ct);
        if (shopper is null)
            return Unauthorized();
        if (shopper.PhoneVerifiedAt is not null)
            return NoContent();

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var issued = await _resetCodes.IssueWithHandleAsync(shopper, ip, ct);
        if (issued is null)
            return Problem(title: "verification-unavailable", statusCode: 429);

        var message = $"OrderDeck dogrulama kodunuz: {issued.Code}. Kod 10 dakika gecerli.";
        try
        {
            await _sms.SendAsync(
                shopper.Phone, message, Services.Sms.SmsKind.Transactional, ct);
        }
        catch (Exception ex)
        {
            await _resetCodes.DiscardAsync(issued.Id, CancellationToken.None);
            if (ct.IsCancellationRequested)
                throw;
            _log.LogWarning(ex,
                "Phone-verification SMS send failed for shopper={ShopperId}",
                shopper.Id);
            return Problem(title: "verification-delivery-failed", statusCode: 503);
        }

        return StatusCode(202);
    }

    [HttpPost("phone-verification/confirm")]
    [EnableRateLimiting("shopper-password")]
    public async Task<IActionResult> ConfirmPhoneVerification(
        [FromBody] ConfirmPhoneVerificationRequest req,
        CancellationToken ct)
    {
        var shopperId = User.GetShopperId();
        if (shopperId is null)
            return Unauthorized();

        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Id == shopperId && s.DeletedAt == null, ct);
        if (shopper is null)
            return Unauthorized();
        if (shopper.PhoneVerifiedAt is not null)
            return NoContent();

        var ok = await _resetCodes.VerifyAndConsumeAsync(
            shopper.Id, req.Code ?? string.Empty, ct);
        if (!ok)
            return Problem(title: "invalid-code", statusCode: 400);

        shopper.PhoneVerifiedAt = DateTimeOffset.UtcNow;
        var boundLicenses = await ResolvePendingLinksAsync(shopper, ct);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Shopper jetonu çakıştı. Hesap gerçekten silindiyse doğrulama
            // damgası yazılmaz; cevap, bu ucun silinmiş-hesap yolundakiyle
            // aynı (Unauthorized). Silinme dışı çakışmada (örn. eşzamanlı
            // OTP üretimi) helper kaydı tamamlar — kod TÜKETİLMİŞTİ, burada
            // reddetmek kullanıcıyı geçerli koduyla çıkmaza sokardı.
            if (await ShopperSaveConflict.DeletedWonAsync(_db, ex, ct))
                return Unauthorized();
        }
        await RederiveBoundPaymentsAsync(shopper.Id, boundLicenses, ct);
        return NoContent();
    }

    // ── ForgotPassword ────────────────────────────────────────────────────────

    public sealed record ForgotPasswordRequest(string Phone);

    [AllowAnonymous]
    [HttpPost("forgot-password")]
    [EnableRateLimiting("shopper-password")]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest req, CancellationToken ct)
    {
        // Self-service SMS OTP. Her zaman 202 (no enumeration leak): geçersiz
        // format / bilinmeyen telefon → sessizce 202, SMS YOK. Yalnızca kayıtlı
        // + soft-delete olmayan shopper'a SMS gider (anti-abuse: rastgele
        // numaraya SMS attırılamaz). OTP maliyetini OrderDeck karşılar.
        if (!PhoneNormalizer.TryNormalize(req.Phone, out var phone))
            return StatusCode(202);

        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Phone == phone, ct);
        if (shopper is null || shopper.DeletedAt is not null)
            return StatusCode(202);

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        // Rate-limit + global tavan servis içinde; throttle/cap → null (SMS yok).
        var code = await _resetCodes.IssueAsync(shopper, ip, ct);
        if (code is not null)
        {
            // GSM-7 güvenli (Türkçe karaktersiz) → tek SMS segmenti.
            var message = $"OrderDeck dogrulama kodunuz: {code}. Kod 10 dakika gecerli.";
            try
            {
                // OTP = hizmet mesajı → İYS-muaf (Transactional, filtre "0").
                await _sms.SendAsync(phone!, message, Services.Sms.SmsKind.Transactional, ct);
            }
            catch (Exception ex)
            {
                // Best-effort: SMS sağlayıcı arızası caller'a sızmaz (yine 202).
                // Müşteri "kod gelmedi → yayıncıdan yardım iste" (escalate) yapabilir.
                _log.LogWarning(ex, "Password-reset SMS send failed for shopper={ShopperId}", shopper.Id);
            }
        }

        return StatusCode(202);
    }

    // ── ResetPassword ─────────────────────────────────────────────────────────

    public sealed record ResetPasswordRequest(string Phone, string Code, string NewPassword);

    [AllowAnonymous]
    [HttpPost("reset-password")]
    [EnableRateLimiting("shopper-password")]
    public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest req, CancellationToken ct)
    {
        if (!PhoneNormalizer.TryNormalize(req.Phone, out var phone))
            return Problem(title: "invalid-code", statusCode: 400);

        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Phone == phone, ct);
        if (shopper is null || shopper.DeletedAt is not null)
            return Problem(title: "invalid-code", statusCode: 400);

        // Parola gücünü kodu tüketmeden önce kontrol et — kullanıcı kısa parola
        // yazarsa kodu boşa harcamasın.
        if ((req.NewPassword ?? "").Length < 8)
            return Problem(title: "weak-password", statusCode: 400);

        // Kod doğrula + tüket (deneme sayacı / expiry / brute-force kilidi serviste).
        var ok = await _resetCodes.VerifyAndConsumeAsync(shopper.Id, req.Code ?? "", ct);
        if (!ok)
            return Problem(title: "invalid-code", statusCode: 400);

        var now = DateTimeOffset.UtcNow;
        shopper.PasswordHash = _passwordHasher.Hash(req.NewPassword!);
        shopper.UpdatedAt = now;
        shopper.AuthVersion++;
        shopper.PhoneVerifiedAt ??= now;
        var boundLicenses = await ResolvePendingLinksAsync(shopper, ct);

        // Aktif refresh token'ları iptal et — eski cihazlar otomatik logout.
        await _refresh.MarkAllRevokedAsync(shopper.Id, now, ct);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Shopper jetonu çakıştı. Hesap gerçekten silindiyse KAYIT
            // DENENMEZ: purge'ün "PURGED" parolasını çalışan bir hash'le
            // ezmek hesap diriltme olurdu; cevap silinmiş-hesap yolundakiyle
            // aynı (numaralandırma sızdırmaz). Silinme dışı çakışmada (örn.
            // eşzamanlı OTP üretimi) helper kaydı tamamlar — kod save'den
            // önce TÜKETİLDİ, reddetmek sıfırlamayı çıkmaza sokardı.
            if (await ShopperSaveConflict.DeletedWonAsync(_db, ex, ct))
                return Problem(title: "invalid-code", statusCode: 400);
        }
        await RederiveBoundPaymentsAsync(shopper.Id, boundLicenses, ct);
        return NoContent();
    }

    // ── ForgotPassword/escalate (manuel fallback) ───────────────────────────────

    [AllowAnonymous]
    [HttpPost("forgot-password/escalate")]
    [EnableRateLimiting("shopper-support-escalate")]
    public async Task<IActionResult> ForgotPasswordEscalate([FromBody] ForgotPasswordRequest req, CancellationToken ct)
    {
        // "SMS gelmedi" fallback'i: eski manuel akış. Bağlı yayıncılara destek
        // talebi açar + push atar; yayıncı panelden/WPF'ten geçici parola yollar.
        if (!PhoneNormalizer.TryNormalize(req.Phone, out var phone))
            return StatusCode(202);

        var shopper = await _db.Shoppers
            .FirstOrDefaultAsync(s => s.Phone == phone, ct);
        if (shopper is null || shopper.DeletedAt is not null)
            return StatusCode(202);

        var activeLinks = await _db.ShopperBroadcasterLinks
            .Where(l => l.ShopperId == shopper.Id && l.LeftAt == null)
            .ToListAsync(ct);

        var now = DateTimeOffset.UtcNow;
        foreach (var link in activeLinks)
        {
            _db.ShopperSupportRequests.Add(new ShopperSupportRequest
            {
                Id = Guid.NewGuid(),
                ShopperId = shopper.Id,
                LicenseId = link.LicenseId,
                Kind = "forgot-password",
                CreatedAt = now,
            });
        }

        if (activeLinks.Count > 0)
            await _db.SaveChangesAsync(ct);

        if (activeLinks.Count > 0)
        {
            try
            {
                await NotifyBroadcastersOfSupportRequestAsync(
                    activeLinks.Select(l => l.LicenseId).Distinct().ToList(),
                    shopper.FullName, ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex,
                    "Support request push fan-out failed for shopper={ShopperId}",
                    shopper.Id);
            }
        }

        return StatusCode(202);
    }

    private async Task NotifyBroadcastersOfSupportRequestAsync(
        IReadOnlyCollection<Guid> licenseIds,
        string shopperName,
        CancellationToken ct)
    {
        // License → CustomerId (yayıncı) eşle. Her customer'a tek push.
        var customerIds = await _db.Licenses
            .Where(l => licenseIds.Contains(l.Id))
            .Select(l => l.CustomerId)
            .Distinct()
            .ToListAsync(ct);

        foreach (var customerId in customerIds)
        {
            await _push.SendToCustomerAsync(
                customerId,
                title: "Destek talebi",
                body: $"{shopperName} parolasını sıfırlamak istiyor",
                data: new Dictionary<string, string>
                {
                    ["type"] = "support-request",
                    ["kind"] = "forgot-password",
                },
                ct: ct);
        }
    }

    // ── ChangePassword ────────────────────────────────────────────────────────

    public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

    [HttpPost("change-password")]
    [EnableRateLimiting("shopper-password")]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest req, CancellationToken ct)
    {
        // 1. Get shopperId from claims (sub or NameIdentifier).
        var shopperId = User.GetShopperId();
        if (shopperId is null)
            return Problem(title: "unauthorized", statusCode: 401);

        // 2. Load shopper
        var shopper = await _db.Shoppers.FirstOrDefaultAsync(s => s.Id == shopperId, ct);
        if (shopper is null || shopper.DeletedAt is not null)
            return Problem(title: "unauthorized", statusCode: 401);

        // 3. Verify current password
        if (!_passwordHasher.Verify(shopper.PasswordHash, req.CurrentPassword))
            return Problem(title: "wrong-current-password", statusCode: 401);

        // 4. Validate new password strength
        if (req.NewPassword.Length < 8)
            return Problem(title: "weak-password", statusCode: 400);

        // 5 & 6. Update password hash and timestamp
        var now = DateTimeOffset.UtcNow;
        shopper.PasswordHash = _passwordHasher.Hash(req.NewPassword);
        shopper.UpdatedAt = now;
        shopper.AuthVersion++;

        // 7. Diğer oturumları düşür. Parola değiştirmenin asıl sebebi çoğu zaman
        // "hesabıma biri girdi" olduğu için, eski refresh token'lar ayakta
        // kalırsa işlem amacını karşılamaz. Bu cihaz da yeniden giriş yapar —
        // token yenilemesi istemcide tutulduğu için burada ayıramıyoruz.
        await _refresh.MarkAllRevokedAsync(shopper.Id, now, ct);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Shopper jetonu çakıştı. Hesap gerçekten silindiyse KAYIT
            // DENENMEZ: purge'ün "PURGED" parolası çalışan bir hash'le
            // ezilmemeli; cevap silinmiş-hesap yolundakiyle aynı (401).
            // Silinme dışı çakışmada helper kaydı tamamlar.
            if (await ShopperSaveConflict.DeletedWonAsync(_db, ex, ct))
                return Problem(title: "unauthorized", statusCode: 401);
        }

        // 8. Return 204
        return NoContent();
    }

    // ── Shared helper ─────────────────────────────────────────────────────────

    private async Task<BroadcasterSummary[]> BuildBroadcastersAsync(Guid shopperId, CancellationToken ct)
    {
        return await _db.ShopperBroadcasterLinks
            .Where(l => l.ShopperId == shopperId && l.LeftAt == null)
            .Include(l => l.License)
            .ThenInclude(lic => lic.Customer)
            .Select(l => new BroadcasterSummary(
                l.LicenseId,
                l.License.Customer.Name,
                l.Platform,
                l.Username))
            .ToArrayAsync(ct);
    }

    /// <summary>Doğrulanmış telefonla bekleyen bağlantıları bağlar (kaydetmez); bağladığı lisansları döner.</summary>
    private async Task<List<Guid>> ResolvePendingLinksAsync(Domain.Shopper shopper, CancellationToken ct)
    {
        var bound = new List<Guid>();
        if (shopper.PhoneVerifiedAt is null)
            return bound;

        var pendingLinks = await _db.ShopperBroadcasterLinks
            .Where(l => l.ShopperId == shopper.Id
                && l.LeftAt == null
                && l.WpfCustomerId == null)
            .ToListAsync(ct);

        foreach (var link in pendingLinks)
        {
            // Aday kimlik anahtarıyla (kayıt adımı 7 ile aynı gerekçe; boş
            // anahtar kimlik değil, koşul filtreli indeksi de kullandırır).
            var identityKey = WpfCustomerProjection.IdentityKeyOf(link.Username);
            var candidates = await _db.WpfCustomerProjections
                .Where(p => p.LicenseId == link.LicenseId
                    && p.Platform == link.Platform
                    && p.IdentityKey == identityKey && p.IdentityKey != ""
                    && p.PurgedAt == null)
                .ToListAsync(ct);
            // Takma ad yedeği, kayıt (adım 7a) ve katılmayla aynı kural: takma ad her
            // zaman sorulur, anahtarda asıl kayıt (eski yazımla açılmış gerçek öbür
            // hesap, KVKK ile silinmiş dahil) olsa da; hedefi R olağan adayların ARDINA
            // eklenir (listede yoksa). Olağan aday doğrulanmış telefonla kanıtlanırsa o
            // kazanır; yoksa telefon R'yi kanıtlarsa bağ R'ye kurulur. Kural ve gerekçe
            // AliasCandidateAsync'te. Silinmiş R, olağan adaylar gibi, aday değildir.
            // Parola sıfırlaması da bu yoldan bağlar. Bu yol geçici satır açmaz:
            // isabetin hedefi okunamazsa bağ beklemede kalır.
            if ((await AliasCandidateAsync(
                        _db, _aliases, link.LicenseId, link.Platform, identityKey, excludePurged: true, ct)).Target
                    is { } aliasTarget
                && candidates.All(c => c.Id != aliasTarget.Id))
                candidates.Add(aliasTarget);
            var match = WpfCustomerLinkMatcher.FindProven(
                candidates, shopper.Phone, shopper.PhoneVerifiedAt);
            if (match is not null)
            {
                link.WpfCustomerId = match.Id;
                bound.Add(link.LicenseId);
            }
        }
        return bound;
    }

    /// <summary>
    /// Takma ad yedeği (yazım düzeltmesi, spec 2026-12-22 §9 #3–5, S5 kural 5): çağıran her zaman sorar, kimlik anahtarında
    /// asıl kayıt olsa da (silinmiş dahil). Anahtarın kaldırılmamış takma adı varsa <see cref="AliasCandidate.Hit"/> doludur
    /// ve <see cref="AliasCandidate.Target"/> onun hedefi, kopya zinciriyle çözülmüş güncel asıl kayıttır (R); yoksa ikisi de
    /// boş. Kaldırılmış takma ad hiç yedek olmaz. Çağıran R'yi olağan adayların ARDINA ekler (listede yoksa), bağı her
    /// zamanki gibi yalnız telefon kanıtı (<see cref="WpfCustomerLinkMatcher.FindProven"/>, kural
    /// <see cref="WpfCustomerLinkMatcher.PhoneProves"/>) kurar. FindProven ilk kanıtlananı döner: olağan adaylar önce geldiği
    /// için eşitlikte olağan aday kazanır (önce olağan eşleşme); takma ad yalnız olağan adaylar kanıtlanmadığında bağlar.
    ///
    /// <para><b>Neden asıl kayıt varken de</b> (karar: Claude, Görev 20 uçtan uca): dar kural (yalnız anahtarda asıl kayıt
    /// yokken) sıraya bağlıydı. Düzeltmeden sonra eski yazımla gerçek başka bir hesabın asıl kaydı doğarsa (sohbet hesabı,
    /// yeni bilgisayarın oynattığı farklı telefonlu form), asıl kişinin (T'nin sahibi) eski yazımla bekleyen bağı OTP'den
    /// sonra doğrulanmış telefonu R'yi kanıtlasa da R'ye hiç bağlanmıyor, müşteri siparişlerini göremiyordu. Yedek güvenlidir:
    /// bağ yalnız R'nin telefonunu OTP ile kanıtlayan Shopper'a kurulur ve <c>Shopper.Phone</c> tekildir; eski yazımın gerçek
    /// öbür sahibi R'nin telefonunu kanıtlayamaz.</para>
    ///
    /// <para>Geçici satır kuralı değişmez: çağıran geçici satırı yalnız olağan aday hiç yokken ve isabet de yokken açar. R
    /// aday olduğu için geçici satır açılmaz; kanıt yoksa bağ beklemede kalır (aday varken kanıt yoksa satır açılmaz kuralı).
    /// Yeni Shopper'ın telefonu kayıtta doğrulanmamıştır, kanıt orada hiç tutmaz. Geçici satır açılsaydı asıl kişi yanlış
    /// yazımla yeni bir asıl kayıt açar, bağ ona kurulur ve OTP sonrası bağlama yalnız bekleyen bağlara baktığı için bağ R'ye
    /// hiç geçmezdi; yanlış yazım da panelde geri doğardı. Beklemedeki bağ OTP'den sonra ya da R'nin itişinde kanıtla
    /// bağlanır.</para>
    ///
    /// <para><b>Okunduğunda kopyaya dönmüş hedef</b> (bütün dal düzeltmesi W8A madde 5): takma ad okuması hedefi çözdükten
    /// sonra, hedefin okumasından önce hedef başka bir kayda birleşebilir (R'nin yanlış yazım olduğu ikinci bir düzeltme ya da
    /// birleştirme işi; zincir <see cref="CustomerIdResolver.MaxHops"/>'ta bir kopyada durduysa da aynısı). Hedef süzgeçsiz
    /// okunur; kopyaysa <see cref="CustomerIdResolver.CanonicalOfAsync(Guid, Guid, CancellationToken)"/> ile bir kez daha
    /// çözülür. Yine asıl kayda varılamazsa <see cref="AliasCandidate.Target"/> boş, <see cref="AliasCandidate.Hit"/> doludur:
    /// çağıran aday var sayar, eski yazımla geçici satır açmaz, bağ beklemede kalır.</para>
    ///
    /// <para>Kayıt, katılma (<see cref="ShopperBroadcastersController"/>) ve OTP sonrası bağlama (parola sıfırlaması dahil)
    /// kuralı buradan okur; senkronun geriye dönük bağ eşleştirmesi aynı kuralı kendi okumasıyla uygular
    /// (<c>LicensesWpfCustomersSyncController</c>). Senkron itişinin takma ad yedeği ise dar kalır (anahtarın asıl kaydı varsa
    /// satır ona katılır): itilen masaüstü satırının kimliği kendi tanıtıcısıdır, Shopper'ınki doğrulanmış telefonudur.
    /// <paramref name="excludePurged"/>: OTP yolu, olağan adayları gibi, silinmiş R'yi aday almaz (isabet yine doludur; o
    /// yol geçici satır açmaz).</para>
    /// </summary>
    internal static async Task<AliasCandidate> AliasCandidateAsync(
        LicenseDbContext db, UsernameAliasReader aliases, Guid licenseId, string platform, string identityKey,
        bool excludePurged, CancellationToken ct)
    {
        var hits = await aliases.FindActiveAsync(licenseId, [(platform, identityKey)], ct);
        if (!hits.TryGetValue((platform, identityKey), out var hit))
            return default;
        var target = await AliasTargetAsync(db, licenseId, hit.TargetCustomerId, ct);
        if (target is { MergedIntoId: not null })
        {
            var canonical = await new CustomerIdResolver(db).CanonicalOfAsync(licenseId, target.Id, ct);
            target = canonical == target.Id ? null : await AliasTargetAsync(db, licenseId, canonical, ct);
            if (target is { MergedIntoId: not null }) target = null;
        }
        if (excludePurged && target is { PurgedAt: not null }) target = null;
        return new AliasCandidate(target, Hit: true);
    }

    /// <summary>Takma adın hedefi, kopya süzgecini aşarak (kopyaya dönmüş hedef de okunur; çağıran ayırır).</summary>
    private static Task<WpfCustomerProjection?> AliasTargetAsync(
        LicenseDbContext db, Guid licenseId, Guid id, CancellationToken ct) =>
        db.WpfCustomerProjections.IgnoreQueryFilters().FirstOrDefaultAsync(p => p.LicenseId == licenseId && p.Id == id, ct);

    /// <summary>Takma ad yedeğinin sonucu (<see cref="AliasCandidateAsync"/>): <paramref name="Target"/> aday listesine
    /// eklenecek güncel asıl kayıt, <paramref name="Hit"/> anahtarın kaldırılmamış takma adı var mı. İsabet var ama hedef
    /// boşsa çağıran aday var sayar: geçici satır açılmaz.</summary>
    internal readonly record struct AliasCandidate(WpfCustomerProjection? Target, bool Hit);

    /// <summary>
    /// Bağ kaydedildikten SONRA (silinmiş hesap yolunda çağrılmaz) shopper'ın bağlanan lisanslardaki dekontlarını türetme
    /// kuralıyla yeniden yazar (spec 2026-10-10 §2.3, S2b planı Karar 10): bağ beklerken gönderilmiş dekont müşterisini alır.
    /// Bağlamayla aynı kayda konmaz; yazım koşulludur, düşerse yanıt değişmez (uyarı logu).
    /// </summary>
    private async Task RederiveBoundPaymentsAsync(Guid shopperId, List<Guid> boundLicenses, CancellationToken ct)
    {
        if (boundLicenses.Count > 0)
            await ShopperCustomerResolver.TryRederivePaymentsAsync(_db, shopperId, boundLicenses, _log, ct);
    }
}
