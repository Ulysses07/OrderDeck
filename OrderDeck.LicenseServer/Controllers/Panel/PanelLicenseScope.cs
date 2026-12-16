using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Auth;

namespace OrderDeck.LicenseServer.Controllers.Panel;

/// <summary>
/// Sahip için ilk aktif lisansı, operatör için bu istekte doğrulanan lisansı seçer.
/// </summary>
internal static class PanelLicenseScope
{
    public static Task<Guid?> ResolveAsync(
        LicenseDbContext db, ClaimsPrincipal user, CancellationToken ct)
    {
        if (!user.IsOperator())
            return ResolveAsync(db, user.GetTenantCustomerId(), ct);

        var license = user.FindFirstValue(TenantClaims.ValidatedOperatorLicenseId);
        return Task.FromResult<Guid?>(Guid.TryParse(license, out var id) ? id : null);
    }

    /// <summary>Tipik kullanımda müşterinin tek lisansı var; birden fazlaysa
    /// ilk aktif olan seçilir.</summary>
    public static Task<Guid?> ResolveAsync(
        LicenseDbContext db, Guid customerId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        return db.Licenses
            .Where(l => l.CustomerId == customerId
                && l.RevokedAt == null
                && l.ExpiresAt > now)
            .OrderBy(l => l.IssuedAt)
            .Select(l => (Guid?)l.Id)
            .FirstOrDefaultAsync(ct);
    }
}
