using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Pages.Admin.Iys;
using OrderDeck.LicenseServer.Services.Iys;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Pages.Admin;

public class AdminIysPageModelTests
{
    private static LicenseDbContext NewDb() => new(new DbContextOptionsBuilder<LicenseDbContext>()
        .UseInMemoryDatabase($"admin-iys-{Guid.NewGuid():N}").Options);

    private static IysConsent Row(string phone, IysPushState state, string? lastError)
    {
        var now = DateTimeOffset.UtcNow;
        return new IysConsent
        {
            Id = Guid.NewGuid(),
            BrandCode = "731734",
            Recipient = phone,
            Status = IysConsentStatus.Onay,
            PushState = state,
            LastError = lastError,
            LastPushedAt = now.AddDays(-2),
            LastLocalEventAt = now.AddDays(-2),
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    [Fact]
    public async Task Uzun_suredir_cevapsiz_Pushed_kayit_sorunlu_listesinde_gorunur()
    {
        // 2026-12-13 → 20: 15 onay 7 gün doğrulanamadı; tek iz günlükteydi.
        var govde = TestPhone.NewNational()[..9];
        var (cevapsiz, normal) = ($"+90{govde}1", $"+90{govde}2");
        using var db = NewDb();
        db.IysConsents.AddRange(
            Row(cevapsiz, IysPushState.Pushed, IysConsentVerifyJob.UnansweredErrorPrefix + ": 30 saattir"),
            Row(normal, IysPushState.Pushed, null));
        await db.SaveChangesAsync();

        var page = new IndexModel(db);
        await page.OnGetAsync(CancellationToken.None);

        page.Problem.Select(r => r.Recipient).Should().Equal(new[] { cevapsiz },
            "yalnız işaretli Pushed satır sorunludur; doğrulama bekleyen normal satır değil");
    }
}
