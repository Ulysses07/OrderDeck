using System.Security.Claims;
using System.Text.Json.Serialization;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Audit;
using OrderDeck.LicenseServer.Services.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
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

    public PanelOperatorsController(LicenseDbContext db, PasswordHasher hasher, IAuditService audit)
    {
        _db = db;
        _hasher = hasher;
        _audit = audit;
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
    /// Sahip, ilk etkin lisansına yeni eleman ekler. Seçilmeyen bölümler kapalıdır. Sahip bir seçim dizisi
    /// gönderdiyse (<c>[]</c> dahil) bağlı lisansın kutucukları, henüz açılmadıysa, davetle aynı veritabanı
    /// işleminde açılır; o andan itibaren lisansın elemanları güncel panel ister.
    /// </summary>
    [HttpPost]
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

        var customerId = User.GetTenantCustomerId();
        var licenseId = await ResolveLicenseAsync(customerId, ct);
        if (licenseId is null)
            return Problem(title: "no-license",
                detail: "Önce lisans aktivasyonu yapmalısın.", statusCode: 400);

        // Aynı license + email tekrarına izin verme.
        var duplicate = await _db.OperatorUsers
            .AnyAsync(o => o.LicenseId == licenseId.Value && o.Email == req.Email, ct);
        if (duplicate)
            return Problem(title: "email-exists", statusCode: 409);

        var now = DateTimeOffset.UtcNow;
        var op = new OperatorUser
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId.Value,
            Email = req.Email.Trim().ToLowerInvariant(),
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
    // GEÇİCİ (Y06): genel bölüm filtresi Y08'de kaydedilene kadar bu eylemi aynı kuralla (sürüm dahil) korur.
    // Y08 filtreyi genel kaydedince bu satır kaldırılır; aksi hâlde filtre iki kez çalışır.
    [TypeFilter(typeof(PanelAccessFilter))]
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

    [HttpDelete("{id:guid}")]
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
