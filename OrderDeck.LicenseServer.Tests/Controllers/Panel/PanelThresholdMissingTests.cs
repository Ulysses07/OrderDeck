using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Controllers.Panel;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

/// <summary>
/// Panel eşiği (<c>OperatorPanel__MinClientVersion</c>) boş ya da ayrıştırılamazken lisans açılmaz. Açılış geri
/// alınamaz ve eşiksiz açılmış lisansın her elemanı güncel panelle bile 409 alır; bu yüzden hata elemanı değil açılış
/// isteğini durdurur. Seçimli davet ve seçim kaydı 503 <c>panel-threshold-missing</c> alır, ne eleman satırı ne maske
/// ne de <c>OperatorSectionsEnabledAt</c> yazılır. Seçimsiz (eski panel) davet lisansı açmadığı için etkilenmez.
/// </summary>
public sealed class PanelThresholdMissingTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v0.1.0")]
    [InlineData("0,1,0")]
    public async Task EsikYokken_SecimLisansiAcmaz(string? min)
    {
        await using var factory = new ThresholdFactory(min);
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        Guid licenseId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var license = new License
            {
                Id = Guid.NewGuid(), LicenseKey = $"key-{Guid.NewGuid():N}", CustomerId = customerId, SkuCode = "STD",
                ActivationSlots = 1, IssuedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
            };
            db.Licenses.Add(license);
            await db.SaveChangesAsync();
            licenseId = license.Id;
        }

        var invitedEmail = $"{Guid.NewGuid():N}@example.test";
        using (var resp = await owner.PostAsJsonAsync("/api/panel/operators", new
               {
                   email = invitedEmail, name = "Ekip", password = $"pwd-{Guid.NewGuid():N}",
                   permissions = new[] { "payments" },
               }))
            await ExpectThresholdMissingAsync(resp, "seçimli davet");

        // Seçimsiz davet lisansı açmaz; eşiksiz de çalışır.
        Guid operatorId;
        using (var resp = await owner.PostAsJsonAsync("/api/panel/operators", new
               {
                   email = $"{Guid.NewGuid():N}@example.test", name = "Eski", password = $"pwd-{Guid.NewGuid():N}",
               }))
        {
            resp.StatusCode.Should().Be(HttpStatusCode.Created, "seçimsiz davet lisans açmaz");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            operatorId = doc.RootElement.GetProperty("id").GetGuid();
        }

        using (var resp = await owner.PutAsJsonAsync($"/api/panel/operators/{operatorId}/permissions",
                   new { permissions = new[] { "orders" }, expectedPermissions = Array.Empty<string>() }))
            await ExpectThresholdMissingAsync(resp, "seçim kaydı");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await db.Licenses.AsNoTracking().Where(l => l.Id == licenseId)
                    .Select(l => l.OperatorSectionsEnabledAt).SingleAsync())
                .Should().BeNull("eşik yokken lisans açılmaz");
            (await db.OperatorUsers.AsNoTracking().AnyAsync(o => o.Email == invitedEmail))
                .Should().BeFalse("reddedilen davet eleman yazmaz");
            (await db.OperatorUsers.AsNoTracking().Where(o => o.Id == operatorId).Select(o => o.SectionMask)
                    .SingleAsync())
                .Should().Be(0, "reddedilen kayıt maskeyi değiştirmez");
        }
    }

    private static async Task ExpectThresholdMissingAsync(HttpResponseMessage resp, string because)
    {
        resp.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, because);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("title").GetString()
            .Should().Be(PanelOperatorsController.PanelThresholdMissingTitle, because);
    }

    private sealed class ThresholdFactory(string? min) : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig =>
            new Dictionary<string, string?> { [OperatorPanelTestKit.ConfigKey] = min };
    }
}
