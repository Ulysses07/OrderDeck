using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Yayıncının gönderici kimliği ucu (her kampanya SMS'ine basılan tacir/esnaf beyanı). Uç owner-only; kayıt Netgsm
/// hesabına bağlı ve beyan anındaki markayla damgalı.
/// </summary>
public sealed class PanelSmsSenderIdentityControllerTests : IDisposable
{
    private const string Url = "/api/panel/netgsm/account/sender-identity";

    // Test başına ayrı fabrika (= ayrı InMemory veritabanı): marka kodu global, lisans başına hesap tekil.
    private readonly ApiFactory _factory = new OperatorPanelApiFactory();

    public void Dispose() => _factory.Dispose();

    private sealed record Seed(HttpClient Client, Guid LicenseId);

    private async Task<Seed> SeedTenantAsync()
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            LicenseKey = "LDK-PSI-" + Guid.NewGuid().ToString("N")[..12],
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();

        return new Seed(client, license.Id);
    }

    private sealed record SeededAccount(Guid Id, string BrandCode);

    private async Task<SeededAccount> SeedAccountAsync(Guid licenseId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var protector = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var account = new NetgsmAccount
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            UserCode = TestPhone.Digits(10),
            PasswordProtected = protector.ProtectPassword($"pw-{Guid.NewGuid():N}"),
            Header = $"OD{TestPhone.Digits(6)}",
            BrandCode = TestPhone.Digits(6),
            Status = NetgsmAccountStatus.Verified,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.NetgsmAccounts.Add(account);
        await db.SaveChangesAsync();
        return new SeededAccount(account.Id, account.BrandCode);
    }

    private async Task<int> IdentityCountAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.SmsSenderIdentities.CountAsync();
    }

    private static object Tacir(string mersisNo) => new
    {
        kind = "tacir",
        mersisNo,
        contactPhone = "0" + TestTaxIds.NewMobileNational(),
    };

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage resp)
    {
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static async Task<string?> TitleAsync(HttpResponseMessage resp)
        => (await JsonAsync(resp)).TryGetProperty("title", out var t) ? t.GetString() : null;

    [Fact]
    public async Task Put_gecerli_tacir_200_ve_sms_satirini_doner()
    {
        var seed = await SeedTenantAsync();
        await SeedAccountAsync(seed.LicenseId);
        var mersis = TestTaxIds.NewMersis();

        var resp = await seed.Client.PutAsJsonAsync(Url, Tacir(mersis));

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await JsonAsync(resp);
        body.GetProperty("status").GetString().Should().Be("ok");
        body.GetProperty("smsLine").GetString().Should().StartWith($"MERSIS:{mersis} Tel:0");

        var read = await JsonAsync(await seed.Client.GetAsync(Url));
        read.GetProperty("status").GetString().Should().Be("ok");
        read.GetProperty("mersisNo").GetString().Should().Be(mersis, "beyan kalıcı yazılmalı");
    }

    [Fact]
    public async Task Put_gecersiz_400()
    {
        var seed = await SeedTenantAsync();
        await SeedAccountAsync(seed.LicenseId);

        var resp = await seed.Client.PutAsJsonAsync(Url, Tacir(TestPhone.Digits(15)));

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await JsonAsync(resp);
        body.GetProperty("title").GetString().Should().Be("invalid-sender-identity");
        body.GetProperty("detail").GetString().Should().Contain("MERSİS", "panel Türkçe iletiyi gösterecek");
        (await IdentityCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Put_hesap_yokken_409()
    {
        var seed = await SeedTenantAsync();

        var resp = await seed.Client.PutAsJsonAsync(Url, Tacir(TestTaxIds.NewMersis()));

        resp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await TitleAsync(resp)).Should().Be("netgsm-account-missing");
        (await IdentityCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Staff_operatore_403()
    {
        var seed = await SeedTenantAsync();
        await SeedAccountAsync(seed.LicenseId);
        var staff = await PanelOperatorHelper.StaffClientAsync(_factory, seed.Client);

        var get = await staff.GetAsync(Url);
        var put = await staff.PutAsJsonAsync(Url, Tacir(TestTaxIds.NewMersis()));

        get.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await TitleAsync(get)).Should().Be("owner-only");
        put.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await TitleAsync(put)).Should().Be("owner-only");
        (await IdentityCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Get_marka_degisince_brand_changed()
    {
        var seed = await SeedTenantAsync();
        var account = await SeedAccountAsync(seed.LicenseId);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            // Beyan anındaki marka hesabın bugünkü markasından farklı.
            await SmsSenderIdentitySeed.AddAsync(db, account.Id, account.BrandCode + "1");
        }

        var resp = await seed.Client.GetAsync(Url);

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonAsync(resp)).GetProperty("status").GetString().Should().Be("brand-changed");
    }

    [Fact]
    public async Task Aktif_lisans_yoksa_400()
    {
        var (client, _, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);

        var get = await client.GetAsync(Url);
        var put = await client.PutAsJsonAsync(Url, Tacir(TestTaxIds.NewMersis()));

        get.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(get)).Should().Be("no-active-license");
        put.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await TitleAsync(put)).Should().Be("no-active-license");
    }
}
