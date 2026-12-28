using System.Security.Claims;
using FluentAssertions;
using OrderDeck.LicenseServer.Services.Auth;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Auth;

/// <summary>
/// <see cref="TenantClaims.GetAuditActorEmail"/>'in gerçek jetonla davranışı <c>PanelOperatorsAuditTests</c>'te. Burada
/// yalnız şemanın bugün üretmediği ham ad: claim eşlemesi kapatılırsa aktör yine "(unknown)"a düşmemeli.
/// </summary>
public class TenantClaimsAuditActorTests
{
    [Fact]
    public void GetAuditActorEmail_reads_the_unmapped_claim_name()
    {
        var email = $"owner-{Guid.NewGuid():N}@example.com";
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("email", email) }, "test"));

        principal.GetAuditActorEmail().Should().Be(email);
    }
}
