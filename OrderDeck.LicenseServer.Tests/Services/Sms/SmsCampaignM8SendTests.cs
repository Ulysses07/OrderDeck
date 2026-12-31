using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sms;

/// <summary>
/// Gönderim işi Netgsm'e giden metni yalnız <see cref="CampaignSmsText"/>'ten,
/// kampanyanın açılışta yazılan kopyalarından kurar (spec
/// 2026-12-25-sms-kampanya-m8-icerik §6.2, §9.6–9.7): <c>Kampanya: {gövde}</c>,
/// kimlik satırı, ret satırı. Kopyası boş kampanya (bu işten önce açılmış)
/// gönderilmez, duraklar. Kopya açılıştaki markaya bağlı (§6.3): hesabın bugünkü
/// markası başkaysa ya da kopyanın markası boşsa kampanya yine duraklar. Test
/// adresi <c>App:PublicBaseUrl = https://test.local</c> (ApiFactory).
/// </summary>
public sealed class SmsCampaignM8SendTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public SmsCampaignM8SendTests(ApiFactory factory) => _factory = factory;

    /// <summary>Hesaba geçerli bir canlı kimlik beyanı yazar: boş kopyayı canlı kimlikten dolduran bir gerileme
    /// kopyasız kampanya testlerini düşürsün.</summary>
    private static async Task DeclareIdentityAsync(LicenseDbContext db, SmsOptOutSeed.SeededLicense license)
    {
        var accountId = await db.NetgsmAccounts
            .Where(a => a.LicenseId == license.LicenseId).Select(a => a.Id).SingleAsync();
        await SmsSenderIdentitySeed.AddAsync(db, accountId, license.BrandCode);
    }

    [Fact]
    public async Task Giden_metin_ibare_govde_kimlik_ret()
    {
        _factory.TenantSms.Clear();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var job = scope.ServiceProvider.GetRequiredService<SmsCampaignSendJob>();

        var license = await SmsOptOutSeed.LicenseAsync(db, accounts);
        var phone = TestPhone.NewE164();
        await SmsOptOutSeed.ConsentAsync(db, license.BrandCode, phone);
        const string body = "Yeni urunler yayinda";
        var line = SmsSenderIdentitySeed.NewLine();
        var recipient = await SmsOptOutSeed.CampaignAsync(db, license, phone, body: body, identityLine: line);

        await job.RunAsync(recipient.CampaignId);

        var saved = await db.SmsCampaignRecipients.AsNoTracking().SingleAsync(r => r.Id == recipient.Id);
        saved.Status.Should().Be("sent");
        _factory.TenantSms.Sent.Should().ContainSingle(m => m.Phone == phone)
            .Which.Text.Should().Be($"Kampanya: {body}\n{line}\nRet: test.local/ret/{saved.OptOutCode}");
    }

    [Fact]
    public async Task Kopyasiz_kampanya_duraklar_ve_gondermez()
    {
        _factory.TenantSms.Clear();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var job = scope.ServiceProvider.GetRequiredService<SmsCampaignSendJob>();

        // Hesap doğrulanmış ve alıcıların İYS onayı var: kampanyayı durduracak
        // tek eksik kopyanın kendisi.
        var license = await SmsOptOutSeed.LicenseAsync(db, accounts);
        var phones = Enumerable.Range(0, 2).Select(_ => TestPhone.NewE164()).ToList();
        foreach (var p in phones) await SmsOptOutSeed.ConsentAsync(db, license.BrandCode, p);
        var rows = await SmsOptOutSeed.CampaignAsync(
            db, license, phones.Select(p => (p, (string?)null)).ToList(), snapshot: false);
        await DeclareIdentityAsync(db, license);
        var campaignId = rows[0].CampaignId;

        await job.RunAsync(campaignId);

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await vdb.SmsCampaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId))
            .Status.Should().Be("paused", "ibaresiz ve kimliksiz ticari SMS gönderilmez (m.8)");
        (await vdb.SmsCampaignRecipients.AsNoTracking().Where(r => r.CampaignId == campaignId).ToListAsync())
            .Should().HaveCount(2).And.OnlyContain(r => r.Status == "pending",
                "eksik kampanyanın, alıcının değil: kitle harcanmaz");
        _factory.TenantSms.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Kimlik_degisse_de_kopya_gider()
    {
        _factory.TenantSms.Clear();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var identities = scope.ServiceProvider.GetRequiredService<SmsSenderIdentityService>();
        var job = scope.ServiceProvider.GetRequiredService<SmsCampaignSendJob>();

        var license = await SmsOptOutSeed.LicenseAsync(db, accounts);
        var phone = TestPhone.NewE164();
        await SmsOptOutSeed.ConsentAsync(db, license.BrandCode, phone);
        var copied = SmsSenderIdentitySeed.NewLine();
        var recipient = await SmsOptOutSeed.CampaignAsync(db, license, phone, identityLine: copied);

        // Kampanya açıldıktan sonra hesap sahibi kimliğini değiştirir (spec §9.6).
        var input = new SenderIdentityInput(
            "esnaf", null, TestTaxIds.NewLetters(8), TestTaxIds.NewVkn(), TestPhone.NewE164());
        SmsSenderIdentityRules.Validate(input, out var values).Should().BeNull();
        (await identities.UpsertAsync(license.LicenseId, values!, CancellationToken.None)).Should().NotBeNull();
        var current = await identities.ResolveLineAsync(license.LicenseId, license.BrandCode, CancellationToken.None);
        current.Should().NotBeNull().And.NotBe(copied, "kimlik gerçekten değişmemişse test bir şey kanıtlamaz");

        await job.RunAsync(recipient.CampaignId);

        var text = _factory.TenantSms.Sent.Should().ContainSingle(m => m.Phone == phone).Which.Text;
        text.Should().Contain(copied, "kampanya önizlenen metinle biter; iş yalnız kopyayı okur");
        text.Should().NotContain(current!);
    }

    /// <summary>
    /// Beyan markaya bağlı (spec §6.3): kampanya A markasında açıldı, hesap sonra B markasıyla yeniden kaydedildi.
    /// Gönderilseydi SMS B'nin başlığı ve İYS markasıyla, A'nın MERSİS/VKN satırını taşıyarak çıkardı. Kişinin B'de de
    /// onayı var: izin kapısı açık, kampanyayı durduracak tek şey marka bağı.
    /// </summary>
    [Fact]
    public async Task Marka_degisince_acik_kampanya_duraklar()
    {
        _factory.TenantSms.Clear();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        var job = scope.ServiceProvider.GetRequiredService<SmsCampaignSendJob>();

        var license = await SmsOptOutSeed.LicenseAsync(db, accounts);
        var brandB = license.BrandCode + "9";
        var phone = TestPhone.NewE164();
        await SmsOptOutSeed.ConsentAsync(db, license.BrandCode, phone);
        await SmsOptOutSeed.ConsentAsync(db, brandB, phone);
        var recipient = await SmsOptOutSeed.CampaignAsync(db, license, phone);

        var account = await db.NetgsmAccounts.SingleAsync(a => a.LicenseId == license.LicenseId);
        account.BrandCode = brandB;
        await db.SaveChangesAsync();

        await job.RunAsync(recipient.CampaignId);

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await vdb.SmsCampaigns.AsNoTracking().SingleAsync(c => c.Id == recipient.CampaignId))
            .Status.Should().Be("paused", "A markasının kimliği B markasında yok sayılır");
        (await vdb.SmsCampaignRecipients.AsNoTracking().SingleAsync(r => r.Id == recipient.Id))
            .Status.Should().Be("pending", "eksik kampanyanın, alıcının değil: kitle harcanmaz");
        _factory.TenantSms.Sent.Should().BeEmpty();
    }

    /// <summary>Kopyalar dolu ama markası boş: kopyanın hangi markaya ait olduğu bilinmiyor, kampanya gönderilmez.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task Kopya_markasi_bossa_duraklar(string? senderBrandCode)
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
        var campaign = await db.SmsCampaigns.SingleAsync(c => c.Id == recipient.CampaignId);
        CampaignSmsText.PartsOf(campaign).Should().NotBeNull("ibare ve kimlik kopyası dolu; eksik olan yalnız marka");
        campaign.SenderBrandCode = senderBrandCode;
        await db.SaveChangesAsync();

        await job.RunAsync(recipient.CampaignId);

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await vdb.SmsCampaigns.AsNoTracking().SingleAsync(c => c.Id == recipient.CampaignId))
            .Status.Should().Be("paused");
        (await vdb.SmsCampaignRecipients.AsNoTracking().SingleAsync(r => r.Id == recipient.Id))
            .Status.Should().Be("pending");
        _factory.TenantSms.Sent.Should().BeEmpty();
    }

    /// <summary>
    /// Review Focus 5: bu işten önce açılmış, hesap kapatmasıyla duraklamış
    /// kampanya, hesap yeniden doğrulanınca (panel kaydı) devam ettirilir. Devam
    /// ettirme kopyayı getirmez: iş onu yine duraklatır, SMS gitmez.
    /// </summary>
    [Fact]
    public async Task Devam_ettirilen_kopyasiz_kampanya_yine_duraklar()
    {
        _factory.TenantSms.Clear();
        Guid campaignId, recipientId, licenseId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
            var license = await SmsOptOutSeed.LicenseAsync(db, accounts);
            var phone = TestPhone.NewE164();
            await SmsOptOutSeed.ConsentAsync(db, license.BrandCode, phone);
            var recipient = await SmsOptOutSeed.CampaignAsync(db, license, phone, snapshot: false);
            await DeclareIdentityAsync(db, license);
            (campaignId, recipientId, licenseId) = (recipient.CampaignId, recipient.Id, license.LicenseId);

            // Duraklatma damgayı ilerletir (CloseAccountAndPauseCampaignsAsync).
            var campaign = await db.SmsCampaigns.SingleAsync(c => c.Id == campaignId);
            campaign.Status = "paused";
            campaign.ClaimedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        // PanelNetgsmAccountController.SaveAsync'in yolu: doğrulanan hesap
        // duraklamış kampanyaları pending'e çeker, çağıran kaydeder.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
            (await accounts.StageResumePausedCampaignsAsync(licenseId, CancellationToken.None)).Should().Be(1);
            await db.SaveChangesAsync();
            (await db.SmsCampaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId))
                .Status.Should().Be("pending");
        }

        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<SmsCampaignSendJob>().RunAsync(campaignId);

        using var verify = _factory.Services.CreateScope();
        var vdb = verify.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await vdb.SmsCampaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId))
            .Status.Should().Be("paused", "devam ettirme kopyayı getirmez");
        (await vdb.SmsCampaignRecipients.AsNoTracking().SingleAsync(r => r.Id == recipientId))
            .Status.Should().Be("pending");
        _factory.TenantSms.Sent.Should().BeEmpty();
    }
}
