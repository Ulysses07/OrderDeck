using System.Security.Claims;
using OrderDeck.LicenseServer.Domain;

namespace OrderDeck.LicenseServer.Services.Auth;

/// <summary>
/// JWT claim name'leri ve principal'dan tenant customer id çözüm helper'ı.
/// Operator auth ile birlikte (PR-5 Faz 2, 2026-05-14) `sub` claim'i artık
/// authenticated principal id'sini taşıyor (Customer veya Operator). Tenant
/// kimliği için yeni `tcid` (tenant customer id) claim'i — tüm tenant
/// query'leri bunu kullanır.
///
/// Backward compat: `tcid` claim'i yoksa (eski token'lar veya henüz refactor
/// edilmemiş kod path'leri), `sub` doğrudan tenant id sayılır (Customer token).
/// </summary>
public static class TenantClaims
{
    /// <summary>Sub: authenticated principal id (Customer.Id veya OperatorUser.Id).</summary>
    public const string Sub = "sub";

    /// <summary>tcid: tenant customer id — License sahibinin Customer.Id'si.
    /// Hem customer hem operator token'larında set edilir.</summary>
    public const string TenantCustomerId = "tcid";

    /// <summary>principal: "customer" veya "operator".</summary>
    public const string PrincipalType = "principal";

    /// <summary>op: OperatorUser.Id, operator token'larında set edilir.</summary>
    public const string OperatorId = "op";

    /// <summary>oprole: operatörün rolü ("staff" | "stock"). Customer token'larında yok.
    /// Ad bilerek "role" değil — JWT handler "role"ü ClaimTypes.Role'e eşliyor.</summary>
    public const string OperatorRole = "oprole";

    /// <summary>Yalnız istek sırasında doğrulanan lisans. JWT'den kabul edilmez.</summary>
    internal const string ValidatedOperatorLicenseId = "validated_operator_license_id";

    /// <summary>Shopper parolası değiştiğinde artırılan access-token sürümü.</summary>
    public const string ShopperAuthVersion = "shopper_auth_version";

    /// <summary>
    /// JWT'den tenant customer id'yi çıkarır. Yeni `tcid` claim'i varsa onu,
    /// yoksa `sub`'a düşer (legacy customer token).
    /// </summary>
    /// <exception cref="InvalidOperationException">İkisi de yoksa.</exception>
    public static Guid GetTenantCustomerId(this ClaimsPrincipal principal)
    {
        var tcid = principal.FindFirst(TenantCustomerId)?.Value;
        if (!string.IsNullOrEmpty(tcid))
            return Guid.Parse(tcid);

        var sub = principal.FindFirst(Sub)?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? throw new InvalidOperationException("sub/tcid claim missing");
        return Guid.Parse(sub);
    }

    /// <summary>
    /// Authenticated principal'ın "operator" olup olmadığını döner. Customer
    /// token'larında false döner.
    /// </summary>
    public static bool IsOperator(this ClaimsPrincipal principal) =>
        principal.FindFirst(PrincipalType)?.Value == "operator";

    /// <summary>
    /// Operatörün rolü. Customer token'larında ve rolsüz eski operator
    /// token'larında null döner — kapı yalnız "stock" değerine tepki verdiği
    /// için eski token'lar davranış değiştirmez.
    /// </summary>
    public static string? GetOperatorRole(this ClaimsPrincipal principal)
        => principal.FindFirst(OperatorRole)?.Value;

    /// <summary>
    /// Denetim satırının aktörü: jetondaki e-posta, yoksa "(unknown)". Jetona <c>email</c> adıyla yazılır, ama
    /// Bearer-Customer şeması gelen claim adlarını eşler (MapInboundClaims varsayılan açık) ve ad
    /// <see cref="ClaimTypes.Email"/> olur; yalnız ham adla okumak her satıra "(unknown)" yazıyordu. Ham ad, eşleme
    /// kapatılırsa diye yedekte. Değer <see cref="AuditLogEntry.AdminUsername"/> sütununa kırpılır: hesap e-postası
    /// 256 karaktere kadar olabilir, sığmayan değer denetim yazımını düşürürdü.
    /// </summary>
    public static string GetAuditActorEmail(this ClaimsPrincipal principal)
    {
        var email = principal.FindFirst(ClaimTypes.Email)?.Value
            ?? principal.FindFirst("email")?.Value
            ?? "(unknown)";
        return email.Length > AuditLogEntry.AdminUsernameMaxLength
            ? email[..AuditLogEntry.AdminUsernameMaxLength]
            : email;
    }

    /// <summary>
    /// Operator id (varsa). Customer token'larında null.
    /// </summary>
    public static Guid? GetOperatorId(this ClaimsPrincipal principal)
    {
        var op = principal.FindFirst(OperatorId)?.Value;
        if (string.IsNullOrEmpty(op)) return null;
        return Guid.Parse(op);
    }

    /// <summary>
    /// Bearer-Shopper token'ından shopper id'yi çıkarır. JWT middleware `sub`
    /// claim'ini bazen <see cref="ClaimTypes.NameIdentifier"/>'a map ediyor;
    /// her ikisi de fallback olarak kontrol edilir. Geçersiz/eksik ise null
    /// (caller Unauthorized döndürür).
    ///
    /// Önceden 4 shopper controller'ında private static helper olarak
    /// tekrarlıyordu — burada konsolide edildi.
    /// </summary>
    public static Guid? GetShopperId(this ClaimsPrincipal principal)
    {
        var sub = principal.FindFirst(Sub)?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(sub, out var id) ? id : null;
    }
}
