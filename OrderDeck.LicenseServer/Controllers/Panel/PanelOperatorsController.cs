using System.Security.Claims;
using System.Text.Json.Serialization;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Yayıncı ekibinin staff hesaplarını yönetir. Owner Customer kendi License'ına
/// staff ekleyebilir, listeleyebilir ve silebilir.
///
/// Faz 1 (2026-05-14): sadece entity + CRUD. Staff hesapları henüz login
/// akışında kullanılmaz — Faz 2'de auth refactor ile aktive olacak.
/// </summary>
[ApiController]
[Route("api/panel/operators")]
[Authorize(AuthenticationSchemes = "Bearer-Customer")]
public sealed class PanelOperatorsController : ControllerBase
{
    private readonly LicenseDbContext _db;
    private readonly PasswordHasher _hasher;
    private readonly IAuditService _audit;
    private readonly IOptions<OperatorPanelOptions> _panel;
    private readonly ILogger<PanelOperatorsController> _log;

    public PanelOperatorsController(LicenseDbContext db, PasswordHasher hasher, IAuditService audit,
        IOptions<OperatorPanelOptions> panel, ILogger<PanelOperatorsController> log)
    {
        _db = db;
        _hasher = hasher;
        _audit = audit;
        _panel = panel;
        _log = log;
    }

    /// <summary>
    /// Davet gövdesi. <see cref="Permissions"/> sahibin seçtiği bölüm anahtarlarıdır; alan yok veya null ise hiçbir
    /// bölüm açılmaz (eski panel), boş dizi de geçerli bir seçimdir. <see cref="Role"/> geriye uyum için saklanır,
    /// seçim üretmez. Bilinmeyen alan (ör. sayısal maske) reddedilir.
    /// </summary>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record InviteRequest(
        string Email, string Name, string Password, string? Role, string[]? Permissions = null);

    /// <summary>Sahibin gördüğü ekip satırı; <see cref="Permissions"/> satırın bölüm anahtarları, sabit sırayla.</summary>
    public sealed record OperatorDto(
        Guid Id,
        Guid LicenseId,
        string Email,
        string Name,
        string Role,
        DateTimeOffset CreatedAt,
        DateTimeOffset? LastLoginAt,
        DateTimeOffset? RevokedAt,
        string[] Permissions);

    /// <summary>
    /// Elemanın gördüğü ekip satırı. Başka üyenin rolü, lisansı ve bölüm seçimi bilerek yok; eleman kendi
    /// seçimini yalnız <c>GET /api/panel/access</c> ile okur.
    /// </summary>
    public sealed record TeamMemberDto(Guid Id, string Name, string Email, DateTimeOffset? LastLoginAt);

    /// <summary>
    /// Seçim kaydı. <see cref="Permissions"/> yeni bölüm anahtarları (<c>[]</c> geçerli), <see cref="ExpectedPermissions"/>
    /// sahibin ekranı açarken okuduğu seçim. İkisi de zorunlu; bilinmeyen alan (rol, sayısal maske) reddedilir.
    /// </summary>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record SetPermissionsRequest(string[] Permissions, string[] ExpectedPermissions);

    /// <summary>Eski seçimle yazan isteğin 409 başlığı; panel güncel satırı yeniden okur, üzerine yazmaz.</summary>
    public const string PermissionsConflictTitle = "permissions-conflict";

    /// <summary>
    /// Panel eşiği (<c>OperatorPanel__MinClientVersion</c>) boş ya da bozukken seçim yazımının 503 başlığı. Açılış
    /// geri alınamaz ve eşiksiz açılmış lisansın her elemanı 409 alırdı; hata elemanı değil açılış isteğini durdurur.
    /// </summary>
    public const string PanelThresholdMissingTitle = "panel-threshold-missing";

    /// <summary>
    /// Sahip, ilk etkin lisansına yeni eleman ekler. Seçilmeyen bölümler kapalıdır. Sahip bir seçim dizisi
    /// gönderdiyse (<c>[]</c> dahil) bağlı lisansın kutucukları, henüz açılmadıysa, davetle aynı veritabanı
    /// işleminde açılır; o andan itibaren lisansın elemanları güncel panel ister.
    /// </summary>
    [HttpPost]
    [PanelAccess(PanelAudience.OwnerOnly)]
    public async Task<IActionResult> Invite([FromBody] InviteRequest req, CancellationToken ct)
    {
        // PR-5 Faz 2: Invite owner-only. Staff operator yeni operator ekleyemez. Alan doğrulamasından önce.
        if (User.IsOperator())
            return Problem(title: "owner-only",
                detail: "Sadece sahip yeni kullanıcı ekleyebilir.", statusCode: 403);

        if (string.IsNullOrWhiteSpace(req.Email) ||
            string.IsNullOrWhiteSpace(req.Name) ||
            string.IsNullOrWhiteSpace(req.Password))
            return Problem(title: "missing-fields", statusCode: 400);

        if (req.Password.Length < 8)
            return Problem(title: "weak-password",
                detail: "Şifre en az 8 karakter olmalı.", statusCode: 400);

        var role = string.IsNullOrWhiteSpace(req.Role)
            ? OperatorRoles.Staff
            : req.Role.Trim().ToLowerInvariant();

        if (!OperatorRoles.IsAssignable(role))
            return Problem(title: "invalid-role",
                detail: "Rol yalnız 'staff' ya da 'stock' olabilir.", statusCode: 400);

        // Rol seçim üretmez; göç eşlemesi (staff → 9, stock → 2) yalnız mevcut kayıtlar içindi.
        var sections = PanelSection.None;
        if (req.Permissions is not null && !PanelSections.TryParse(req.Permissions, out sections))
            return Problem(title: "invalid-permissions",
                detail: "Bölüm seçimi geçersiz.", statusCode: 400);
        if (req.Permissions is not null && ThresholdMissing() is { } missing)
            return missing;

        var customerId = User.GetTenantCustomerId();
        var licenseId = await ResolveLicenseAsync(customerId, ct);
        if (licenseId is null)
            return Problem(title: "no-license",
                detail: "Önce lisans aktivasyonu yapmalısın.", statusCode: 400);

        // Aynı license + email tekrarına izin verme. Karşılaştırma satıra yazılan biçimle (kırpılmış, küçük harf):
        // ham değerle aransaydı "A@x" ile "a@x" denetimden geçip benzersiz dizine çarpar, 409 yerine 500 dönerdi.
        var email = req.Email.Trim().ToLowerInvariant();
        var duplicate = await _db.OperatorUsers
            .AnyAsync(o => o.LicenseId == licenseId.Value && o.Email == email, ct);
        if (duplicate)
            return Problem(title: "email-exists", statusCode: 409);

        var now = DateTimeOffset.UtcNow;
        var op = new OperatorUser
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId.Value,
            Email = email,
            Name = req.Name.Trim(),
            PasswordHash = _hasher.Hash(req.Password),
            Role = role,
            // Yeni yazıcı 0 dahil değeri açıkça yazar (null yalnız eski imajın satırıdır).
            SectionMask = (int)sections,
            CreatedAt = now
        };

        // Hesap ve lisansın açılışı tek işlemde: biri düşerse ikisi de geri alınır.
        var relational = _db.Database.IsRelational();
        await using var transaction = relational ? await _db.Database.BeginTransactionAsync(ct) : null;
        _db.OperatorUsers.Add(op);
        if (req.Permissions is not null && !relational)
        {
            // InMemory: koşullu toplu güncelleme ve eşzamanlılık yok; aynı kural izlenen varlıkla uygulanır.
            var license = await _db.Licenses.SingleAsync(l => l.Id == licenseId.Value, ct);
            license.OperatorSectionsEnabledAt ??= now;
        }
        await _db.SaveChangesAsync(ct);
        if (req.Permissions is not null && relational)
        {
            // Yalnız boşken yazar: yarışta önce commit eden işlemin tarihi ezilmez (UPDATE hedef satırı RCSI'da da
            // son commit'ten, kilitle okur).
            await _db.Licenses
                .Where(l => l.Id == licenseId.Value && l.OperatorSectionsEnabledAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.OperatorSectionsEnabledAt, now), ct);
        }
        if (transaction is not null) await transaction.CommitAsync(ct);

        // Audit: kim hangi staff'ı ekledi (owner attribution).
        await _audit.LogCustomerEventAsync(
            customerId, GetActorEmail(),
            AuditEvents.OperatorInvited, AuditTargets.Operator, op.Id.ToString(),
            new { op.Email, op.Name, op.Role, op.LicenseId },
            HttpContext.Connection.RemoteIpAddress?.ToString(), ct);

        return Created($"/api/panel/operators/{op.Id}", ToDto(op));
    }

    /// <summary>
    /// Hesabın bütün lisanslarındaki ekip. Sahip satırları bölüm anahtarlarıyla, en az bir kullanılabilir bölümü
    /// olan eleman yalnız <see cref="TeamMemberDto"/> alır; sahip için satır üretilmez. Seçim her istekte
    /// değişebildiği için yanıt saklanmaz.
    /// </summary>
    [HttpGet]
    [PanelAccess(PanelAudience.UsableSection)]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";

        var customerId = User.GetTenantCustomerId();
        var licenseIds = await _db.Licenses
            .Where(l => l.CustomerId == customerId)
            .Select(l => l.Id)
            .ToListAsync(ct);

        var team = _db.OperatorUsers
            .Where(o => licenseIds.Contains(o.LicenseId))
            .OrderByDescending(o => o.CreatedAt);

        // Operatör buraya yalnız filtreden kullanılabilir bölümle gelir; başka üyenin seçimi sorgulanmaz bile.
        if (User.IsOperator())
        {
            var members = await team
                .Select(o => new TeamMemberDto(o.Id, o.Name, o.Email, o.LastLoginAt))
                .ToListAsync(ct);
            return Ok(members);
        }

        var rows = await team
            .Select(o => new
            {
                o.Id, o.LicenseId, o.Email, o.Name, o.Role,
                o.CreatedAt, o.LastLoginAt, o.RevokedAt, o.SectionMask,
            })
            .ToListAsync(ct);
        // Maske sorgudan sonra anahtarlara çevrilir (davet yanıtıyla aynı kural, ToDto).
        return Ok(rows.Select(o => new OperatorDto(
            o.Id, o.LicenseId, o.Email, o.Name, o.Role,
            o.CreatedAt, o.LastLoginAt, o.RevokedAt, PermissionKeys(o.SectionMask))).ToList());
    }

    /// <summary>
    /// Sahip bir elemanın bölüm seçimini kaydeder. Yalnız bu müşterinin etkin lisansına bağlı, iptal edilmemiş eleman
    /// satırı hedeflenir; sahip hesabı bu tabloda olmadığı için hiçbir yoldan güncellenmez. Maske, beklenen (sahibin
    /// okuduğu) seçim hâlâ satırdaysa tek koşullu güncellemeyle değişir: eski seçimle yazan sekme 409 alır, aynı
    /// isteğin tekrarı 200 alır. Rol, yenileme oturumları ve bağlı lisans değişmez. İlk başarılı kayıt (<c>[]</c> ve
    /// mevcut seçimi onaylama dahil) bağlı lisansın kutucuklarını, henüz açılmadıysa, aynı veritabanı işleminde açar.
    /// </summary>
    [HttpPut("{id:guid}/permissions")]
    [PanelAccess(PanelAudience.OwnerOnly)]
    public async Task<IActionResult> SetPermissions(Guid id, [FromBody] SetPermissionsRequest req, CancellationToken ct)
    {
        Response.Headers[HeaderNames.CacheControl] = "no-store";

        if (User.IsOperator())
            return Problem(title: "owner-only",
                detail: "Sadece sahip ekip yetkilerini değiştirebilir.", statusCode: 403);

        if (req?.Permissions is null || req.ExpectedPermissions is null
            || !PanelSections.TryParse(req.Permissions, out var requested)
            || !PanelSections.TryParse(req.ExpectedPermissions, out var expected))
            return Problem(title: "invalid-permissions",
                detail: "Bölüm seçimi geçersiz.", statusCode: 400);
        if (ThresholdMissing() is { } missing)
            return missing;

        var customerId = User.GetTenantCustomerId();
        var now = DateTimeOffset.UtcNow;
        // Kimlik doğrulamasıyla (ValidateOperatorAsync) aynı kapsam: etkin, bu müşterinin lisansındaki iptalsiz eleman.
        var target = _db.OperatorUsers.Where(o => o.Id == id && o.RevokedAt == null
            && o.License.CustomerId == customerId && o.License.RevokedAt == null && o.License.ExpiresAt > now);
        var expectedMask = (int)expected;
        var requestedMask = (int)requested;

        if (!_db.Database.IsRelational())
        {
            // InMemory: koşullu toplu güncelleme ve eşzamanlılık yok; aynı kural izlenen varlıkla uygulanır.
            var row = await target.Include(o => o.License).SingleOrDefaultAsync(ct);
            if (row is null) return NotFound();
            if (PanelAccess.FromMask(row.SectionMask) != expected)
                return PanelAccess.FromMask(row.SectionMask) == requested ? Ok(ToDto(row)) : PermissionsConflict();
            row.SectionMask = requestedMask;
            row.License.OperatorSectionsEnabledAt ??= now;
            await _db.SaveChangesAsync(ct);
            return Ok(ToDto(row));
        }

        // Maske ve lisansın açılışı tek işlemde: biri düşerse ikisi de geri alınır.
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        // Kontrol satırın kendisinde: hedef satır kilitle ve son commit'ten değerlendirilir (RCSI'da da), arada
        // yazan diğer sekme veya silme bu güncellemeyi sıfır satıra düşürür. Null maske hiçbir bölüm açmaz, [] sayılır.
        var changed = await target
            .Where(o => o.SectionMask == expectedMask || (expectedMask == 0 && o.SectionMask == null))
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.SectionMask, requestedMask), ct);

        var current = await target.AsNoTracking().SingleOrDefaultAsync(ct);
        if (changed == 0)
        {
            // Yarış kaybı, eski seçim, silinmiş veya yabancı satır: hiçbir şey yazılmadı, açılış denenmez.
            if (current is null) return NotFound();
            return PanelAccess.FromMask(current.SectionMask) == requested ? Ok(ToDto(current)) : PermissionsConflict();
        }

        // Güncellenen satır bu işlemde kilitli; okuma kendi yazımını görür.
        if (current is null)
            throw new InvalidOperationException("Güncellenen eleman satırı aynı işlemde okunamadı.");

        // Y07 ile aynı açılış kuralı: yalnız boşken yazar, yarışta önce commit eden işlemin tarihi ezilmez.
        await _db.Licenses
            .Where(l => l.Id == current.LicenseId && l.OperatorSectionsEnabledAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.OperatorSectionsEnabledAt, now), ct);
        await transaction.CommitAsync(ct);

        return Ok(ToDto(current));
    }

    /// <summary>
    /// Seçim yazımından (ve lisans açılışından) önce panel eşiği: boş ya da ayrıştırılamıyorsa 503, hiçbir şey
    /// yazılmaz. Eşik geçerliyse null.
    /// </summary>
    private ObjectResult? ThresholdMissing()
    {
        if (_panel.Value.ParseMinClientVersion() is not null) return null;
        _log.LogError("Panel eşiği {Key} boş ya da bozuk; bölüm seçimi yazılmadı, lisans açılmadı.",
            $"{OperatorPanelOptions.Section}__{nameof(OperatorPanelOptions.MinClientVersion)}");
        return Problem(title: PanelThresholdMissingTitle,
            detail: "Ekip yetkileri şu an kaydedilemiyor. Biraz sonra yeniden dene.", statusCode: 503);
    }

    private ObjectResult PermissionsConflict() =>
        Problem(title: PermissionsConflictTitle,
            detail: "Bu elemanın yetkileri sen ekranı açtıktan sonra değişti. Güncel seçimi görüp yeniden kaydet.",
            statusCode: 409);

    [HttpDelete("{id:guid}")]
    [PanelAccess(PanelAudience.OwnerOnly)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        // PR-5 Faz 2: Delete owner-only.
        if (User.IsOperator())
            return Problem(title: "owner-only",
                detail: "Sadece sahip kullanıcı silebilir.", statusCode: 403);

        var customerId = User.GetTenantCustomerId();
        var op = await _db.OperatorUsers
            .Include(o => o.License)
            .FirstOrDefaultAsync(o => o.Id == id, ct);
        if (op is null) return NotFound();
        if (op.License.CustomerId != customerId) return NotFound();   // hide existence

        _db.OperatorUsers.Remove(op);
        await _db.SaveChangesAsync(ct);

        // Audit: kim hangi staff'ı sildi.
        await _audit.LogCustomerEventAsync(
            customerId, GetActorEmail(),
            AuditEvents.OperatorDeleted, AuditTargets.Operator, op.Id.ToString(),
            new { op.Email, op.Name, op.Role, op.LicenseId },
            HttpContext.Connection.RemoteIpAddress?.ToString(), ct);

        return NoContent();
    }

    /// <summary>JWT'deki email claim'ini alır; yoksa "(unknown)". Audit
    /// attribution için kullanılır.</summary>
    private string GetActorEmail() =>
        User.FindFirst("email")?.Value ?? "(unknown)";

    private static OperatorDto ToDto(OperatorUser o) =>
        new(o.Id, o.LicenseId, o.Email, o.Name, o.Role,
            o.CreatedAt, o.LastLoginAt, o.RevokedAt, PermissionKeys(o.SectionMask));

    /// <summary>Null veya geçersiz maske boş dizi olur; doğrulamayla aynı çeviri (<see cref="PanelAccess.FromMask"/>).</summary>
    private static string[] PermissionKeys(int? mask) => PanelSections.Keys(PanelAccess.FromMask(mask));

    private async Task<Guid?> ResolveLicenseAsync(Guid customerId, CancellationToken ct)
    {
        // Şu an her customer'ın tipik olarak tek lisansı var; tipik kullanım
        // bunu varsayabilir. Birden fazla varsa ilk aktif olanı seçeriz.
        var now = DateTimeOffset.UtcNow;
        return await _db.Licenses
            .Where(l => l.CustomerId == customerId
                && l.RevokedAt == null
                && l.ExpiresAt > now)
            .OrderBy(l => l.IssuedAt)
            .Select(l => (Guid?)l.Id)
            .FirstOrDefaultAsync(ct);
    }

}
