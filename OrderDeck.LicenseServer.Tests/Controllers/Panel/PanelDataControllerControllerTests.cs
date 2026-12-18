using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>KVKK K-3: yayıncı veri sorumlusu bilgilerini panelden girer; yalnız hesap sahibi okur ve değiştirir (Y08: panel
/// tüketicisi olmayan profil elemana kapalı). Silinmiş yayıncının hâlâ geçerli erişim jetonu yazamaz.</summary>
public sealed class PanelDataControllerControllerTests : IClassFixture<OperatorPanelApiFactory>
{
    private const string Path = "/api/panel/data-controller";
    /// <summary>KEP örneği: gerçek bir KEP sağlayıcısının alan adı değil (public repo, gerçek veri yok).</summary>
    private const string Kep = "ornek@kep.example.test";
    private readonly ApiFactory _factory;
    public PanelDataControllerControllerTests(OperatorPanelApiFactory factory) => _factory = factory;

    private sealed record ProfileDto(string LegalName, string PostalAddress, string KvkkEmail, string? KepAddress);
    private sealed record Resp(ProfileDto? Profile);

    private async Task<(HttpClient Client, Guid CustomerId)> OwnerAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.Licenses.Add(new License { Id = Guid.NewGuid(), LicenseKey = $"LDK-DC-{Guid.NewGuid():N}", CustomerId = customerId,
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30) });
        await db.SaveChangesAsync();
        return (client, customerId);
    }

    private static object Body(string email = "kvkk@example.test") => new
    {
        legalName = "Örnek Ticaret Ltd. Şti.", postalAddress = "Örnek Mah. 1. Sok. No:2 İstanbul", kvkkEmail = email,
        kepAddress = Kep,
    };

    [Fact]
    public async Task Sahip_kaydeder_ve_okur()
    {
        var (client, _) = await OwnerAsync();
        (await (await client.GetAsync(Path)).Content.ReadFromJsonAsync<Resp>())!.Profile.Should().BeNull();

        var put = await client.PutAsJsonAsync(Path, Body());

        put.StatusCode.Should().Be(HttpStatusCode.OK);
        var read = (await (await client.GetAsync(Path)).Content.ReadFromJsonAsync<Resp>())!.Profile!;
        read.Should().Be(new ProfileDto("Örnek Ticaret Ltd. Şti.", "Örnek Mah. 1. Sok. No:2 İstanbul", "kvkk@example.test", Kep));
    }

    [Fact]
    public async Task Gecersiz_alan_400_doner()
    {
        var (client, _) = await OwnerAsync();
        var put = await client.PutAsJsonAsync(Path, Body(email: "gecersiz"));
        put.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await put.Content.ReadAsStringAsync()).Should().Contain("invalid-field");
    }

    /// <summary>Y08: profil (veri sorumlusu bilgisi) yalnız sahibe ayrılır; dokuz bölümü açık eleman da okuyamaz, yazamaz.
    /// Ret bağlamadan önce gelir, bozuk gövde de 403 alır; kayıt değişmez.</summary>
    [Fact]
    public async Task Profil_yalniz_sahibe_511li_elemana_kapali()
    {
        var (owner, customerId) = await OwnerAsync();
        (await owner.PutAsJsonAsync(Path, Body())).StatusCode.Should().Be(HttpStatusCode.OK);
        var staff = await PanelOperatorHelper.StaffClientAsync(_factory, owner);
        await ExpectOwnerOnlyAsync(await staff.GetAsync(Path), "okuma");
        await ExpectOwnerOnlyAsync(await staff.PutAsJsonAsync(Path, Body(email: "baska@example.test")), "yazma");
        await ExpectOwnerOnlyAsync(await staff.PutAsync(Path, new StringContent("{", Encoding.UTF8, "application/json")),
            "bozuk gövde");

        (await (await owner.GetAsync(Path)).Content.ReadFromJsonAsync<Resp>())!.Profile!.KvkkEmail
            .Should().Be("kvkk@example.test", "elemanın yazması kayıt bırakmaz");
        using var scope = _factory.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().DataControllerProfileVersions
            .CountAsync(v => v.CustomerId == customerId)).Should().Be(1);
    }

    /// <summary>
    /// Y08: son kullanılabilir bölümü kapanan eleman aynı jetonla Ekip'i, profili ve cihaz kaydını kaybeder; oturumu
    /// sürer. Erişim okuması boş diziyle 200, yenileme çalışır, yeni jetonla da liste kapalı kalır, çıkış başarılı.
    /// Son izin ya ikinci bağlamdan (doğrudan kayıt) ya da Y09'un gerçek sahip isteğiyle (PUT) kaldırılır.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SonKutu_EkipVeProfilKapali_OturumAcik(bool sahipIstegi)
    {
        var (owner, _) = await OwnerAsync();
        var email = $"staff-{Guid.NewGuid():N}@example.test";
        var secret = $"pw-{Guid.NewGuid():N}";
        var memberName = $"uye-{Guid.NewGuid():N}";
        var invited = await owner.PostAsJsonAsync("/api/panel/operators",
            new { email, password = secret, name = memberName, permissions = new[] { "orders" } });
        invited.StatusCode.Should().Be(HttpStatusCode.Created);
        var memberId = (await invited.Content.ReadFromJsonAsync<InvitedBody>())!.Id;
        var otherEmail = $"diger-{Guid.NewGuid():N}@example.test";
        var otherName = $"diger-{Guid.NewGuid():N}";
        var otherInvite = await owner.PostAsJsonAsync("/api/panel/operators",
            new { email = otherEmail, password = $"pw-{Guid.NewGuid():N}", name = otherName, permissions = new[] { "payments" } });
        otherInvite.StatusCode.Should().Be(HttpStatusCode.Created);
        var other = new TeamMember(
            (await otherInvite.Content.ReadFromJsonAsync<InvitedBody>())!.Id, otherEmail, otherName);
        var self = new TeamMember(memberId, email, memberName);

        var client = _factory.CreateClient().WithCurrentPanel();
        var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password = secret });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var session = (await login.Content.ReadFromJsonAsync<OperatorSession>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        (await client.GetAsync("/api/panel/operators")).StatusCode.Should().Be(HttpStatusCode.OK, "ilk Ekip okuması");

        if (sahipIstegi)
        {
            // Sahip son kutuyu Ekip'ten kaldırır: açılışta okuduğu seçim beklenen dizi olarak gider.
            var put = await owner.PutAsJsonAsync($"/api/panel/operators/{memberId}/permissions",
                new { permissions = Array.Empty<string>(), expectedPermissions = new[] { "orders" } });
            put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
            (await put.Content.ReadFromJsonAsync<AccessBody>())!.Permissions.Should().BeEmpty();
        }
        else
        {
            // İkinci bağlam: son izin kalkar.
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var row = await db.OperatorUsers.SingleAsync(o => o.Email == email);
            row.SectionMask = 0;
            await db.SaveChangesAsync();
        }

        await ExpectClosedAsync(client, other, self);
        var refresh = await client.PostAsJsonAsync("/api/v1/auth/operator-refresh", new { refreshToken = session.RefreshToken });
        refresh.StatusCode.Should().Be(HttpStatusCode.OK, await refresh.Content.ReadAsStringAsync());
        var renewed = (await refresh.Content.ReadFromJsonAsync<OperatorSession>())!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", renewed.Token);
        await ExpectClosedAsync(client, other, self);
        (await client.PostAsJsonAsync("/api/v1/auth/operator-logout", new { refreshToken = renewed.RefreshToken }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary>Ekip listesinin taşıdığı üye bilgileri; kapalı yanıtta hiçbiri bulunmamalı.</summary>
    private sealed record TeamMember(Guid Id, string Email, string Name);

    private static async Task ExpectClosedAsync(HttpClient client, params TeamMember[] members)
    {
        var team = await client.GetAsync("/api/panel/operators");
        var teamBody = await team.Content.ReadAsStringAsync();
        team.StatusCode.Should().Be(HttpStatusCode.Forbidden, teamBody);
        teamBody.Should().Contain(PanelAccessFilter.SectionForbiddenTitle);
        foreach (var member in members)
            foreach (var value in new[] { member.Id.ToString(), member.Email, member.Name })
                teamBody.Should().NotContainEquivalentOf(value, "gövdede üye bilgisi yok");
        await ExpectOwnerOnlyAsync(await client.GetAsync(Path), "profil");
        var device = await client.PostAsJsonAsync("/api/panel/devices",
            new { deviceId = $"d-{Guid.NewGuid():N}", platform = "android", pushToken = $"t-{Guid.NewGuid():N}" });
        device.StatusCode.Should().Be(HttpStatusCode.Forbidden, "cihaz kaydı kullanılabilir bölüm ister");
        var access = await client.GetAsync("/api/panel/access");
        access.StatusCode.Should().Be(HttpStatusCode.OK);
        (await access.Content.ReadFromJsonAsync<AccessBody>())!.Permissions.Should().BeEmpty();
    }

    private static async Task ExpectOwnerOnlyAsync(HttpResponseMessage resp, string because)
    {
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{because}: {raw}");
        raw.Should().Contain(PanelAccessFilter.OwnerOnlyTitle, because).And.NotContain("Örnek Ticaret", because);
    }

    private sealed record OperatorSession(string Token, string RefreshToken);
    private sealed record AccessBody(string[] Permissions);
    private sealed record InvitedBody(Guid Id);

    [Fact]
    public async Task Silinmis_yayicinin_hala_gecerli_jetonu_bilgi_yazamaz()
    {
        // KVKK silmesi müşteri satırını anonimleştirip bırakır; Bearer-Customer kimlik neslini her istekte denetlemez, erişim
        // jetonu süresi dolana kadar (15 dk) geçerli kalır. O pencerede açık panelden gelen yazım anonim müşteriye yeni kişisel
        // veri (ad, adres) ve sürüm satırı bırakırdı: artık görünmez ama veritabanında ve yedeklerde durur.
        var (client, customerId) = await OwnerAsync();
        string email;
        using (var scope = _factory.Services.CreateScope())
            email = (await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().Customers.AsNoTracking()
                .SingleAsync(c => c.Id == customerId)).Email;
        using var admin = await AdminApiClientAsync();
        (await admin.PostAsJsonAsync($"/api/v1/admin/customers/{customerId}/purge", new { confirmEmail = email }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var put = await client.PutAsJsonAsync(Path, Body());

        put.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await put.Content.ReadAsStringAsync()).Should().Contain("customer-purged");
        using var verify = _factory.Services.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.DataControllerProfiles.AnyAsync(p => p.CustomerId == customerId)).Should().BeFalse();
        (await db.DataControllerProfileVersions.AnyAsync(v => v.CustomerId == customerId)).Should().BeFalse();
    }

    /// <summary>Yönetim API'si istemcisi (KVKK silmesi için); kullanıcı adı ve parola üretilir.</summary>
    private async Task<HttpClient> AdminApiClientAsync()
    {
        string adminToken;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            var jwt = scope.ServiceProvider.GetRequiredService<JwtTokenService>();
            var admin = new AdminUser
            {
                Id = Guid.NewGuid(), Username = $"a-{Guid.NewGuid():N}", PasswordHash = hasher.Hash($"p-{Guid.NewGuid():N}"),
                CreatedAt = DateTimeOffset.UtcNow,
            };
            db.AdminUsers.Add(admin);
            await db.SaveChangesAsync();
            adminToken = jwt.IssueAdminToken(admin.Id, admin.Username).Token;
        }
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        return client;
    }
}
