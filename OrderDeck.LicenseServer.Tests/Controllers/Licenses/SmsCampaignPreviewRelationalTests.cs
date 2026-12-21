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
/// Toplu SMS önizlemesi gerçek SQL Server'da çalışmalı. 21.12.2026'da prod'da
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
    public async Task Onizleme_yalniz_izinli_bagli_alicilari_sayar()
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
            "izinsiz, ayrılmış ve silinmiş müşteri sayılmamalı");
        body.SegmentsPerMessage.Should().Be(1);
        body.TotalCredits.Should().Be(2);
        body.Sufficient.Should().BeTrue("doğrulanmış Netgsm hesabı var");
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

        AddShopper(db, license.Id, consent: true);
        AddShopper(db, license.Id, consent: true);
        AddShopper(db, license.Id, consent: false);
        AddShopper(db, license.Id, consent: true, leftAt: DateTimeOffset.UtcNow);
        AddShopper(db, license.Id, consent: true, deletedAt: DateTimeOffset.UtcNow);

        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        db.NetgsmAccounts.Add(new NetgsmAccount
        {
            Id = Guid.NewGuid(),
            LicenseId = license.Id,
            // UserCode kolonu 32 karakter — gerçek SQL keser.
            UserCode = $"user-{Guid.NewGuid():N}"[..32],
            PasswordProtected = accounts.ProtectPassword($"pw-{Guid.NewGuid():N}"),
            Header = "ORDERDECK",
            BrandCode = Random.Shared.Next(100000, 999999).ToString(),
            Status = NetgsmAccountStatus.Verified,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return license.Id;
    }

    private static void AddShopper(
        LicenseDbContext db, Guid licenseId, bool consent,
        DateTimeOffset? leftAt = null, DateTimeOffset? deletedAt = null)
    {
        var shopper = new OrderDeck.LicenseServer.Domain.Shopper
        {
            Id = Guid.NewGuid(),
            FullName = "S " + Guid.NewGuid().ToString("N")[..6],
            Phone = "+90500" + Guid.NewGuid().ToString("N")[..7],
            PasswordHash = $"h-{Guid.NewGuid():N}",
            Address = "addr",
            SmsConsent = consent,
            DeletedAt = deletedAt,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.Shoppers.Add(shopper);
        db.ShopperBroadcasterLinks.Add(new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(),
            ShopperId = shopper.Id,
            LicenseId = licenseId,
            Platform = "youtube",
            Username = "u-" + Guid.NewGuid().ToString("N")[..8],
            JoinedAt = DateTimeOffset.UtcNow,
            LeftAt = leftAt,
        });
    }
}
