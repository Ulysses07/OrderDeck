using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// Toplu SMS önizlemesi gerçek SQL Server'da çalışmalı ve kitleyi markanın
/// İYS onaylarından saymalı. 21.12.2026'da prod'da
/// her önizleme 500 döndü: alıcı sayımı EF Core'un ilişkisel sorgu
/// derleyicisinde InvalidOperationException ile çöküyordu. InMemory sağlayıcı
/// sorguyu çevirmediği için bunu göstermez; WPF'in Gönder düğmesi başarılı
/// önizlemeye bağlı olduğundan gönderim de tamamen kapanmıştı.
/// </summary>
[Collection(SqlServerCollection.Name)]
[Trait("Category", "Testcontainers")]
public sealed class SmsCampaignPreviewRelationalTests : IAsyncLifetime
{
    private readonly SqlServerContainerFixture _sql;
    private RelationalApiFactory _factory = null!;

    public SmsCampaignPreviewRelationalTests(SqlServerContainerFixture sql) => _sql = sql;

    public async Task InitializeAsync()
        => _factory = new RelationalApiFactory(await _sql.CreateDatabaseAsync());

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private sealed record PreviewResponse(
        int RecipientCount, int SegmentsPerMessage, int TotalCredits,
        int CreditsRemaining, bool Sufficient);

    [Fact]
    public async Task Onizleme_markanin_gonderilebilir_IYS_onaylarini_sayar()
    {
        var (_, customerId, jwt) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = await SeedAsync(customerId);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        var response = await client.PostAsJsonAsync(
            $"/api/v1/licenses/{licenseId}/sms-campaigns/preview",
            new { messageBody = "Canli yayindayiz!" });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<PreviewResponse>();
        body!.RecipientCount.Should().Be(2,
            "RET, doğrulanmamış, İYS RET ve başka marka sayılmamalı");
        body.SegmentsPerMessage.Should().Be(1);
        body.TotalCredits.Should().Be(2);
        body.Sufficient.Should().BeTrue(
            "doğrulanmış Netgsm hesabı ve markasında gönderici kimliği var (kimlik sorgusu da SQL'e çevrildi)");
    }

    private async Task<Guid> SeedAsync(Guid customerId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = "smsp-" + Guid.NewGuid().ToString("N"),
            CustomerId = customerId,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);

        var brandCode = Random.Shared.Next(100000, 999999).ToString();
        AddIys(db, brandCode, IysConsentStatus.Onay, IysConsentStatus.Onay);
        AddIys(db, brandCode, IysConsentStatus.Onay, IysConsentStatus.Onay);
        AddIys(db, brandCode, IysConsentStatus.Ret, IysConsentStatus.Ret);
        AddIys(db, brandCode, IysConsentStatus.Onay, null);
        AddIys(db, brandCode, IysConsentStatus.Onay, IysConsentStatus.Ret);
        AddIys(db, brandCode + "9", IysConsentStatus.Onay, IysConsentStatus.Onay);

        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var account = new NetgsmAccount
        {
            Id = Guid.NewGuid(),
            LicenseId = license.Id,
            // UserCode kolonu 32 karakter — gerçek SQL keser.
            UserCode = $"user-{Guid.NewGuid():N}"[..32],
            PasswordProtected = accounts.ProtectPassword($"pw-{Guid.NewGuid():N}"),
            Header = "ORDERDECK",
            BrandCode = brandCode,
            Status = NetgsmAccountStatus.Verified,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.NetgsmAccounts.Add(account);
        await db.SaveChangesAsync();
        // Gönderici kimliği (m.8): önizleme onu hesap üzerinden çözer. Hesap
        // satırı önce yazılır: kimlik ona yabancı anahtarla bağlı.
        await SmsSenderIdentitySeed.AddAsync(db, account.Id, brandCode);
        return license.Id;
    }

    private static void AddIys(
        LicenseDbContext db, string brandCode, IysConsentStatus status, IysConsentStatus? verified)
    {
        var now = DateTimeOffset.UtcNow;
        db.IysConsents.Add(new IysConsent
        {
            Id = Guid.NewGuid(),
            BrandCode = brandCode,
            Recipient = "+90500" + Random.Shared.Next(1_000_000, 9_999_999),
            Status = status,
            LastVerifiedStatus = verified,
            LastVerifiedAt = verified is null ? null : now,
            PushState = IysPushState.Confirmed,
            ConsentDate = now,
            LastLocalEventAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        });
    }
}
