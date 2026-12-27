using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sms;

/// <summary>
/// Gönderim işi her ticari SMS'e alıcıya özel ret satırını ekler (spec
/// §6.1–6.2). Kural: kodu diskte olmayan alıcıya ticari SMS gitmez. Test
/// adresi <c>App:PublicBaseUrl = https://test.local</c> (ApiFactory).
/// </summary>
public sealed class SmsOptOutSendTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public SmsOptOutSendTests(ApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Giden_metin_govde_arti_alicinin_satiri()
    {
        _factory.TenantSms.Clear();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var job = scope.ServiceProvider.GetRequiredService<SmsCampaignSendJob>();

        var license = await SmsOptOutSeed.LicenseAsync(db, accounts);
        var phone = TestPhone.NewE164();
        await SmsOptOutSeed.ConsentAsync(db, license.BrandCode, phone);
        var line = SmsSenderIdentitySeed.NewLine();
        var recipient = await SmsOptOutSeed.CampaignAsync(
            db, license, phone, body: "Bugun canli yayindayiz", identityLine: line);

        await job.RunAsync(recipient.CampaignId);

        var saved = await db.SmsCampaignRecipients.AsNoTracking().SingleAsync(r => r.Id == recipient.Id);
        saved.Status.Should().Be("sent");
        saved.OptOutCode.Should().MatchRegex("^[0-9A-Za-z]{8}$");
        // Ret satırı en sonda, m.8 içeriğinden (ibare + kimlik satırı) sonra.
        _factory.TenantSms.Sent.Should().ContainSingle(m => m.Phone == phone)
            .Which.Text.Should().Be(
                $"Kampanya: Bugun canli yayindayiz\n{line}\nRet: test.local/ret/{saved.OptOutCode}");
    }

    [Fact]
    public async Task Her_alicinin_kodu_farkli()
    {
        _factory.TenantSms.Clear();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var job = scope.ServiceProvider.GetRequiredService<SmsCampaignSendJob>();

        var license = await SmsOptOutSeed.LicenseAsync(db, accounts);
        var phones = Enumerable.Range(0, 3).Select(_ => TestPhone.NewE164()).ToList();
        foreach (var p in phones) await SmsOptOutSeed.ConsentAsync(db, license.BrandCode, p);
        var rows = await SmsOptOutSeed.CampaignAsync(db, license, phones.Select(p => (p, (string?)null)).ToList());

        await job.RunAsync(rows[0].CampaignId);

        var saved = await db.SmsCampaignRecipients.AsNoTracking()
            .Where(r => r.CampaignId == rows[0].CampaignId).ToListAsync();
        saved.Select(r => r.OptOutCode).Should().OnlyHaveUniqueItems().And.NotContainNulls();
        foreach (var r in saved)
        {
            _factory.TenantSms.Sent.Should().ContainSingle(m => m.Phone == r.Phone)
                .Which.Text.Should().EndWith("/ret/" + r.OptOutCode);
        }
    }

    [Fact]
    public async Task Kod_gonderimden_once_diskte()
    {
        _factory.TenantSms.Clear();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var job = scope.ServiceProvider.GetRequiredService<SmsCampaignSendJob>();

        var license = await SmsOptOutSeed.LicenseAsync(db, accounts);
        var phone = TestPhone.NewE164();
        await SmsOptOutSeed.ConsentAsync(db, license.BrandCode, phone);
        var recipient = await SmsOptOutSeed.CampaignAsync(db, license, phone);

        string? codeOnDiskAtSend = null;
        _factory.TenantSms.OnSent = _ =>
        {
            // Ayrı kapsam = işin izlediği nesneler değil, kaydedilmiş durum.
            using var probe = _factory.Services.CreateScope();
            codeOnDiskAtSend = probe.ServiceProvider.GetRequiredService<LicenseDbContext>()
                .SmsCampaignRecipients.AsNoTracking()
                .Single(r => r.Id == recipient.Id).OptOutCode;
        };

        await job.RunAsync(recipient.CampaignId);

        codeOnDiskAtSend.Should().NotBeNull("SMS operatöre gittiğinde kod diskte olmalı; yoksa bağlantı hiçbir satırı bulamaz");
        _factory.TenantSms.Sent.Should().ContainSingle(m => m.Phone == phone)
            .Which.Text.Should().EndWith("/ret/" + codeOnDiskAtSend);
    }

    [Fact]
    public async Task Mevcut_kod_korunur()
    {
        _factory.TenantSms.Clear();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var job = scope.ServiceProvider.GetRequiredService<SmsCampaignSendJob>();

        var license = await SmsOptOutSeed.LicenseAsync(db, accounts);
        var phone = TestPhone.NewE164();
        await SmsOptOutSeed.ConsentAsync(db, license.BrandCode, phone);
        var code = SmsOptOutSeed.NewCode();
        var recipient = await SmsOptOutSeed.CampaignAsync(db, license, phone, code: code);

        await job.RunAsync(recipient.CampaignId);

        (await db.SmsCampaignRecipients.AsNoTracking().SingleAsync(r => r.Id == recipient.Id))
            .OptOutCode.Should().Be(code);
        _factory.TenantSms.Sent.Should().ContainSingle(m => m.Phone == phone)
            .Which.Text.Should().EndWith("/ret/" + code);
    }
}
