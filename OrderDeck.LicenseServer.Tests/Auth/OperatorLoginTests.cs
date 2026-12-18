using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Auth;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Auth;

/// <summary>
/// PR-5 Faz 2 (2026-05-14): operator login + tenant resolve helper tests.
///
/// Doğrulama:
///  - POST /api/v1/auth/operator-login → valid creds, JWT döner
///  - JWT'deki tcid claim'i License sahibi Customer.Id'sine işaret eder
///  - Operator token'la tenant-scoped panel endpoint'leri çalışır
///    (owner'ın gördüğü payment/order/shipment'ları görür)
///  - PanelOperatorsController POST/DELETE owner-only (operator 403)
///  - Revoked license → 403
///  - Wrong password → 401
/// </summary>
public class OperatorLoginTests : IClassFixture<OperatorPanelApiFactory>
{
    private readonly ApiFactory _factory;
    public OperatorLoginTests(OperatorPanelApiFactory factory) => _factory = factory;

    private sealed record OperatorLoginResp(
        string Token, DateTimeOffset ExpiresAt,
        Guid OperatorId, Guid TenantCustomerId,
        string Email, string Name, string Role,
        string RefreshToken, DateTimeOffset RefreshExpiresAt);

    private sealed record OperatorDto(
        Guid Id, Guid LicenseId, string Email, string Name, string Role,
        DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, DateTimeOffset? RevokedAt);

    private static string FreshPassword() => "pwd-" + Guid.NewGuid().ToString("N");

    /// <summary>
    /// Owner customer + license seed + 1 invited operator. <paramref name="permissions"/> verilmezse davet seçimsizdir
    /// (eski panel gibi): eleman hiçbir bölüm almaz, lisansın kutucukları açılmaz. Verilirse açık seçim lisansı açar ve
    /// elemanın girişi güncel panel başlığı ister.
    /// </summary>
    private async Task<(HttpClient ownerClient, Guid ownerCustomerId, Guid licenseId,
        string operatorEmail, string operatorPassword)> SeedOwnerAndOperatorAsync(
        string? role = null, string[]? permissions = null)
    {
        var (ownerClient, ownerCustomerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

        Guid licenseId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var license = new License
            {
                Id = Guid.NewGuid(),
                LicenseKey = "LDK-OPLOGIN-" + Guid.NewGuid().ToString("N"),
                CustomerId = ownerCustomerId,
                SkuCode = "STD",
                ActivationSlots = 1,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
            };
            db.Licenses.Add(license);
            await db.SaveChangesAsync();
            licenseId = license.Id;
        }

        var opEmail = $"op-{Guid.NewGuid():N}@example.com";
        var opPassword = FreshPassword();
        var invite = permissions is null
            ? await ownerClient.PostAsJsonAsync("/api/panel/operators", new
            {
                email = opEmail, name = "Staff", password = opPassword, role
            })
            : await ownerClient.PostAsJsonAsync("/api/panel/operators", new
            {
                email = opEmail, name = "Staff", password = opPassword, role, permissions
            });
        invite.EnsureSuccessStatusCode();

        return (ownerClient, ownerCustomerId, licenseId, opEmail, opPassword);
    }

    private async Task<OperatorLoginResp> LoginAsync(string email, string password)
    {
        using var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<OperatorLoginResp>())!;
    }

    [Fact]
    public async Task OperatorLogin_returns_jwt_with_tenant_customer_id()
    {
        var (_, ownerCustomerId, _, email, password) = await SeedOwnerAndOperatorAsync();

        var anon = _factory.CreateClient();
        var resp = await anon.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await resp.Content.ReadFromJsonAsync<OperatorLoginResp>();
        body.Should().NotBeNull();
        body!.TenantCustomerId.Should().Be(ownerCustomerId);
        body.Role.Should().Be("staff");
        body.Token.Should().NotBeNullOrEmpty();
        body.RefreshToken.Should().NotBeNullOrEmpty();
        body.RefreshExpiresAt.Should().BeAfter(body.ExpiresAt);

        // Seçimsiz davet (Y07): rol staff kalır ama hiçbir bölüm açılmaz, lisansın kutucukları da açılmaz; başlıksız
        // eski panel girişi bu yüzden sürer.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var op = await db.OperatorUsers.Include(o => o.License).SingleAsync(o => o.Id == body.OperatorId);
        op.SectionMask.Should().Be(0);
        op.License.OperatorSectionsEnabledAt.Should().BeNull();
    }

    [Fact]
    public void OperatorYenilemeVeCikis_StokRoluneAcik_YenilemeSinirli()
    {
        var refresh = typeof(AuthController).GetMethod(nameof(AuthController.OperatorRefresh));
        var logout = typeof(AuthController).GetMethod(nameof(AuthController.OperatorLogout));
        refresh.Should().NotBeNull();
        logout.Should().NotBeNull();
        // Y08: eski stok işareti yerine ortak oturum kuralı; bölümü olmayan eleman da yenileyip çıkabilir.
        refresh!.GetCustomAttribute<PanelAccessAttribute>()?.Audience.Should().Be(PanelAudience.AnyOperator);
        logout!.GetCustomAttribute<PanelAccessAttribute>()?.Audience.Should().Be(PanelAudience.AnyOperator);
        (refresh.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName).Should().Be("auth-refresh");
    }

    [Theory]
    [InlineData(OperatorRoles.Owner)]
    [InlineData("unknown")]
    public async Task DesteklenmeyenRol_Giris401_OturumAcmaz(string role)
    {
        var (_, _, _, email, password) = await SeedOwnerAndOperatorAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var op = await db.OperatorUsers.SingleAsync(o => o.Email == email);
        op.Role = role;
        await db.SaveChangesAsync();

        using var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password });

        using var assertions = new AssertionScope();
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await db.OperatorUsers.AsNoTracking().SingleAsync(o => o.Id == op.Id)).LastLoginAt.Should().BeNull();
        (await db.OperatorRefreshSessions.CountAsync(s => s.OperatorId == op.Id)).Should().Be(0);
        (await db.OperatorRefreshTokens.CountAsync(t => t.Session.OperatorId == op.Id)).Should().Be(0);
    }

    [Theory]
    [InlineData(OperatorRoles.Owner)]
    [InlineData("unknown")]
    public async Task DesteklenmeyenRol_Yenileme401_DegeriTuketmezVeDevamOlusturmaz(string role)
    {
        var (_, _, _, email, password) = await SeedOwnerAndOperatorAsync();
        var login = await LoginAsync(email, password);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var op = await db.OperatorUsers.SingleAsync(o => o.Id == login.OperatorId);
        op.Role = role;
        await db.SaveChangesAsync();
        var tokens = db.OperatorRefreshTokens.AsNoTracking().Where(t => t.Session.OperatorId == op.Id);
        var originalHash = await tokens.Select(t => t.TokenHash).SingleAsync();

        using var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/operator-refresh", new { login.RefreshToken });

        using var assertions = new AssertionScope();
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await db.OperatorRefreshSessions.CountAsync(s => s.OperatorId == op.Id)).Should().Be(1);
        (await tokens.CountAsync()).Should().Be(1);
        (await tokens.SingleAsync(t => t.TokenHash == originalHash)).ConsumedAt.Should().BeNull();
    }

    [Fact]
    public async Task SahipVeOperator_YenilemeVeCikisBirbiriniEtkilemez()
    {
        var (owner, customerId, _, email, password) = await SeedOwnerAndOperatorAsync(OperatorRoles.Stock);
        var login = await LoginAsync(email, password);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var customer = await db.Customers.SingleAsync(c => c.Id == customerId);
        var grant = await scope.ServiceProvider.GetRequiredService<RefreshTokenService>()
            .IssueAsync(customer.Id, customer.AuthVersion, null, default);
        var ownerRequest = new { refreshToken = grant.RawToken };
        var operatorRequest = new { login.RefreshToken };

        using var anon = _factory.CreateClient();
        (await anon.PostAsJsonAsync("/api/v1/auth/refresh", operatorRequest))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anon.PostAsJsonAsync("/api/v1/auth/operator-refresh", ownerRequest))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anon.PostAsJsonAsync("/api/v1/auth/operator-logout", ownerRequest))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await owner.PostAsJsonAsync("/api/v1/auth/logout", operatorRequest))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var stock = _factory.CreateClient();
        stock.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        (await stock.PostAsJsonAsync("/api/v1/auth/logout", operatorRequest))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await anon.PostAsJsonAsync("/api/v1/auth/refresh", ownerRequest))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await anon.PostAsJsonAsync("/api/v1/auth/operator-refresh", operatorRequest))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OperatorCikisi_TuketilmisDegerleYalnizIlgiliOturumuKapatir()
    {
        var (owner, _, _, email, password) = await SeedOwnerAndOperatorAsync();
        var first = await LoginAsync(email, password);
        var otherEmail = $"op-{Guid.NewGuid():N}@example.test";
        var otherPassword = FreshPassword();
        (await owner.PostAsJsonAsync("/api/panel/operators",
            new { email = otherEmail, name = "Depo", password = otherPassword })).EnsureSuccessStatusCode();
        var other = await LoginAsync(otherEmail, otherPassword);

        using var anon = _factory.CreateClient();
        var original = new { first.RefreshToken };
        var rotate = await anon.PostAsJsonAsync("/api/v1/auth/operator-refresh", original);
        rotate.StatusCode.Should().Be(HttpStatusCode.OK);
        var next = (await rotate.Content.ReadFromJsonAsync<OperatorLoginResp>())!;
        (await anon.PostAsJsonAsync("/api/v1/auth/operator-refresh", original))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await anon.PostAsJsonAsync("/api/v1/auth/operator-logout", new { refreshToken = Guid.NewGuid().ToString("N") }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await anon.PostAsJsonAsync("/api/v1/auth/operator-logout", original))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await anon.PostAsJsonAsync("/api/v1/auth/operator-refresh", new { next.RefreshToken }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anon.PostAsJsonAsync("/api/v1/auth/operator-refresh", new { other.RefreshToken }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OperatorLogin_wrong_password_401()
    {
        var (_, _, _, email, _) = await SeedOwnerAndOperatorAsync();
        var anon = _factory.CreateClient();
        var resp = await anon.PostAsJsonAsync("/api/v1/auth/operator-login",
            new { email, password = "wrong" });
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task OperatorLogin_unknown_email_401()
    {
        var anon = _factory.CreateClient();
        var resp = await anon.PostAsJsonAsync("/api/v1/auth/operator-login",
            new { email = "ghost@example.com", password = "anything" });
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task OperatorLogin_revoked_license_403()
    {
        var (_, _, licenseId, email, password) = await SeedOwnerAndOperatorAsync();

        // Revoke license
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var lic = await db.Licenses.FirstAsync(l => l.Id == licenseId);
            lic.RevokedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var anon = _factory.CreateClient();
        var resp = await anon.PostAsJsonAsync("/api/v1/auth/operator-login",
            new { email, password });
        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Operator_token_can_access_tenant_scoped_endpoints()
    {
        // Owner seeds an operator + creates a Payment via sync endpoint. Y07: ödeme bölümü açıkça seçilir; açık seçim
        // lisansın kutucuklarını açtığı için eleman güncel panelden girer.
        var (ownerClient, _, licenseId, email, password) =
            await SeedOwnerAndOperatorAsync(permissions: ["payments"]);

        // Owner pushes a payment so tenant has data.
        var paymentId = Guid.NewGuid();
        var pushResp = await ownerClient.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/payments/sync",
            new
            {
                payments = new[]
                {
                    new { id = paymentId, payerName = "Operator Visible", amount = 99m,
                          paidAt = DateTimeOffset.UtcNow, referansNo = "OP-VISIBLE",
                          pdfHash = (string?)null }
                }
            });
        pushResp.EnsureSuccessStatusCode();

        // Operator logs in, hits PanelPaymentsController.List
        var anon = _factory.CreateClient();
        (await anon.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict, "açık lisansta başlıksız giriş eski paneldir");
        anon.WithCurrentPanel();
        var loginResp = await anon.PostAsJsonAsync("/api/v1/auth/operator-login",
            new { email, password });
        loginResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var login = await loginResp.Content.ReadFromJsonAsync<OperatorLoginResp>();

        var opClient = _factory.CreateClient().WithCurrentPanel();
        opClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.Token);

        var paymentsResp = await opClient.GetAsync("/api/panel/payments?status=pending");
        paymentsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await paymentsResp.Content.ReadAsStringAsync();
        body.Should().Contain("OP-VISIBLE",
            "operator inherits the owner's tenant data via tcid claim");
    }

    [Fact]
    public async Task Operator_cannot_invite_another_operator()
    {
        var (_, _, _, email, password) = await SeedOwnerAndOperatorAsync();
        var anon = _factory.CreateClient();
        var loginResp = await anon.PostAsJsonAsync("/api/v1/auth/operator-login",
            new { email, password });
        var login = await loginResp.Content.ReadFromJsonAsync<OperatorLoginResp>();

        var opClient = _factory.CreateClient();
        opClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.Token);

        var inviteAsOp = await opClient.PostAsJsonAsync("/api/panel/operators", new
        {
            email = "newbie@example.com", name = "Newbie",
            password = FreshPassword()
        });
        inviteAsOp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Operator_cannot_delete_operator()
    {
        var (ownerClient, _, _, email, password) = await SeedOwnerAndOperatorAsync();

        // Owner creates a second operator that the first will try to delete.
        var victimEmail = $"victim-{Guid.NewGuid():N}@example.com";
        var createResp = await ownerClient.PostAsJsonAsync("/api/panel/operators", new
        {
            email = victimEmail, name = "Victim", password = FreshPassword()
        });
        var victim = await createResp.Content.ReadFromJsonAsync<OperatorDto>();

        // First operator logs in, tries to delete the second
        var anon = _factory.CreateClient();
        var loginResp = await anon.PostAsJsonAsync("/api/v1/auth/operator-login",
            new { email, password });
        var login = await loginResp.Content.ReadFromJsonAsync<OperatorLoginResp>();

        var opClient = _factory.CreateClient();
        opClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.Token);

        var del = await opClient.DeleteAsync($"/api/panel/operators/{victim!.Id}");
        del.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Operator_can_list_team_members()
    {
        var (_, _, licenseId, email, password) = await SeedOwnerAndOperatorAsync();

        // Y06: liste kullanılabilir bölüm ister; üye göçteki gibi dokuz bölümü açık hazırlanır.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var member = await db.OperatorUsers.SingleAsync(o => o.LicenseId == licenseId && o.Email == email);
            member.SectionMask = (int)PanelSection.All;
            await db.SaveChangesAsync();
        }

        var anon = _factory.CreateClient();
        var loginResp = await anon.PostAsJsonAsync("/api/v1/auth/operator-login",
            new { email, password });
        var login = await loginResp.Content.ReadFromJsonAsync<OperatorLoginResp>();

        var opClient = _factory.CreateClient();
        opClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.Token);

        var listResp = await opClient.GetAsync("/api/panel/operators");
        listResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = await listResp.Content.ReadFromJsonAsync<List<OperatorDto>>();
        rows!.Should().ContainSingle(r => r.Email == email);
        // Eleman görünümü başka üyenin rolünü ve lisansını taşımaz.
        rows.Should().OnlyContain(r => r.Role == null && r.LicenseId == Guid.Empty);
    }
}
