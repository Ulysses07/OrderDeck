using System.Collections.Concurrent;
using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Pages.Public;

/// <summary>
/// Kampanya SMS'indeki ret bağlantısının sayfası (spec §6.3–6.4). GET hiçbir
/// şey yazmaz: bağlantı önizlemeleri ve tarayıcı ön yüklemesi GET'i
/// kendiliğinden tetikler. RET yalnız düğmenin POST'unda, o kampanyanın
/// yayıncısının markasına yazılır (Model A).
/// </summary>
public sealed class SmsOptOutPageTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public SmsOptOutPageTests(ApiFactory factory) => _factory = factory;

    private sealed record Seeded(
        SmsOptOutSeed.SeededLicense License, Guid RecipientId, Guid CampaignId,
        string Phone, string Code, string? Header);

    private async Task<Seeded> SeedAsync(
        ApiFactory? factory = null, bool verifiedAccount = true, bool withSenderHeader = true)
    {
        using var scope = (factory ?? _factory).Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();

        var license = await SmsOptOutSeed.LicenseAsync(db, accounts, verifiedAccount);
        var phone = TestPhone.NewE164();
        if (verifiedAccount) await SmsOptOutSeed.ConsentAsync(db, license.BrandCode, phone);
        var code = SmsOptOutSeed.NewCode();
        var header = withSenderHeader ? SmsOptOutSeed.NewHeader() : null;
        var recipient = await SmsOptOutSeed.CampaignAsync(
            db, license, phone, code: code, status: "sent", senderHeader: header);
        return new Seeded(license, recipient.Id, recipient.CampaignId, phone, code, header);
    }

    /// <summary>Tarayıcı gibi davranan istemci: çerez tutar ve User-Agent
    /// gönderir (ispat alanı; gerçek tarayıcı her istekte gönderir).</summary>
    private HttpClient NewClient(ApiFactory? factory = null)
    {
        var client = (factory ?? _factory).CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (optout-test)");
        return client;
    }

    /// <summary>Kişinin okuduğu metin: etiketler atılır, HTML kodlaması çözülür,
    /// boşluklar teke iner. Cümle iddiaları biçimlendirmeye bağlı kalmasın
    /// (ör. iys.org.tr bir bağlantı olabilir).</summary>
    private static async Task<string> TextAsync(HttpResponseMessage resp)
    {
        var html = await resp.Content.ReadAsStringAsync();
        var text = WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " "));
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ")
            .Replace(" .", ".").Replace("( ", "(").Replace(" )", ")");
    }

    /// <summary>Düğmeye basmak: sayfayı aç, antiforgery jetonunu al, POST et.
    /// <paramref name="tokenFrom"/> verilirse jeton o (geçerli) sayfadan alınır —
    /// geçersiz bağlantının sayfasında form yok.</summary>
    private static async Task<HttpResponseMessage> PressAsync(
        HttpClient client, string path, string? tokenFrom = null)
    {
        var page = await client.GetAsync(tokenFrom ?? path);
        var token = AdminLoginHelper.ExtractAntiForgeryToken(await page.Content.ReadAsStringAsync());
        return await client.PostAsync(path, new FormUrlEncodedContent(
            new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
    }

    private async Task<List<IysConsentEvent>> EventsAsync(Guid recipientId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<LicenseDbContext>()
            .IysConsentEvents.AsNoTracking()
            .Where(e => e.SourceTable == "SmsCampaignRecipient" && e.SourceId == recipientId)
            .ToListAsync();
    }

    private async Task<SmsCampaignRecipient> RecipientAsync(Guid id)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<LicenseDbContext>()
            .SmsCampaignRecipients.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    private async Task<IysConsent> ConsentAsync(string brandCode, string phone)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<LicenseDbContext>()
            .IysConsents.AsNoTracking()
            .SingleAsync(c => c.BrandCode == brandCode && c.Recipient == phone);
    }

    [Fact]
    public async Task Get_gecerli_kod_baslik_ve_dugme_gosterir_hicbir_sey_yazmaz()
    {
        var s = await SeedAsync();
        s.Header.Should().NotBe(s.License.AccountHeader, "testin anlamı: başlık kampanyadan okunur, hesaptan değil");

        var resp = await NewClient().GetAsync($"/ret/{s.Code}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var text = await TextAsync(resp);
        text.Should().Contain($"{s.Header} kampanya SMS'lerini almak istemiyorsanız aşağıdaki düğmeye basın.");
        text.Should().Contain("SMS almak istemiyorum");
        text.Should().NotContain(s.License.AccountHeader);
        text.Should().NotContain(s.Phone[3..], "sayfa kişinin numarasını göstermez");
        (await EventsAsync(s.RecipientId)).Should().BeEmpty("GET hiçbir şey yazmaz");
        (await RecipientAsync(s.RecipientId)).OptedOutAt.Should().BeNull();
    }

    [Fact]
    public async Task Get_yapisik_ekli_kod_ayni_sayfayi_verir()
    {
        var s = await SeedAsync();

        var resp = await NewClient().GetAsync($"/ret/{s.Code}B001");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await TextAsync(resp)).Should().Contain($"{s.Header} kampanya SMS'lerini almak istemiyorsanız");
    }

    [Fact]
    public async Task Post_RET_yazar()
    {
        var s = await SeedAsync();
        var before = DateTimeOffset.UtcNow;

        var resp = await PressAsync(NewClient(), $"/ret/{s.Code}");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await TextAsync(resp)).Should().Contain(
            $"Tamam. {s.Header} size artık kampanya SMS'i göndermeyecek. İsteğiniz en geç 3 iş günü içinde İleti Yönetim Sistemi'ne (İYS) de işlenecek.");

        var ev = (await EventsAsync(s.RecipientId)).Should().ContainSingle().Subject;
        ev.EventType.Should().Be(IysConsentEventType.LocalRevoke);
        ev.Status.Should().Be(IysConsentStatus.Ret);
        ev.BrandCode.Should().Be(s.License.BrandCode);
        ev.LicenseId.Should().Be(s.License.LicenseId);
        ev.Recipient.Should().Be(s.Phone);
        ev.ProofUserAgent.Should().NotBeNullOrEmpty("ispat alanları diğer kaynaklarla aynı");

        var consent = await ConsentAsync(s.License.BrandCode, s.Phone);
        consent.Status.Should().Be(IysConsentStatus.Ret);
        consent.PushState.Should().Be(IysPushState.Pending, "ret 3 iş günü içinde İYS'ye itilecek");
        consent.PushDeadline.Should().BeAfter(before);

        (await RecipientAsync(s.RecipientId)).OptedOutAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Ikinci_post_yeni_olay_yazmaz()
    {
        var s = await SeedAsync();
        var client = NewClient();
        // Çift basış / yenileme: aynı formdan (aynı jetonla) iki POST.
        var page = await client.GetAsync($"/ret/{s.Code}");
        var token = AdminLoginHelper.ExtractAntiForgeryToken(await page.Content.ReadAsStringAsync());
        FormUrlEncodedContent Form() => new(new Dictionary<string, string> { ["__RequestVerificationToken"] = token });
        await client.PostAsync($"/ret/{s.Code}", Form());

        var again = await client.PostAsync($"/ret/{s.Code}", Form());

        (await TextAsync(again)).Should().Contain("Bu numara için SMS izni zaten geri çekilmiş.");
        (await EventsAsync(s.RecipientId)).Should().ContainSingle("yenileme ya da çift basış ispatı çoğaltmaz");
    }

    /// <summary>
    /// Kişi bağlantıyla reddettikten sonra formdan yeniden onay verirse izin
    /// yeniden açılır. Eski SMS'teki bağlantı o zaman "zaten geri çekilmiş"
    /// dememeli: düğmeyi göstermeli ve basılınca yeni bir RET yazmalı. Karar
    /// yalnız bağlantının kendi kaydına (OptedOutAt) değil, o yayıncıdaki
    /// güncel onaya bakar.
    /// </summary>
    [Fact]
    public async Task Yeniden_onaydan_sonra_eski_baglanti_yine_ret_verir()
    {
        var s = await SeedAsync();
        var client = NewClient();
        await PressAsync(client, $"/ret/{s.Code}");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var iys = scope.ServiceProvider.GetRequiredService<OrderDeck.LicenseServer.Services.Iys.IysConsentCollector>();
            await iys.RecordAsync(
                // İlk RET'ten sonra, ikinci basıştan önce: collector yalnız daha yeni olayı uygular.
                s.License.LicenseId, s.Phone, consented: true, occurredAt: DateTimeOffset.UtcNow,
                sourceTable: "IntakeFormSubmission", sourceId: Guid.NewGuid(), ip: null, userAgent: null);
            await db.SaveChangesAsync();
        }
        (await ConsentAsync(s.License.BrandCode, s.Phone)).Status.Should().Be(IysConsentStatus.Onay, "ön koşul: izin yeniden açık");

        var page = await client.GetAsync($"/ret/{s.Code}");
        var text = await TextAsync(page);
        text.Should().Contain("SMS almak istemiyorum", "izin açıkken eski bağlantı da ret verebilmeli");
        text.Should().NotContain("zaten geri çekilmiş");

        await PressAsync(client, $"/ret/{s.Code}");

        (await ConsentAsync(s.License.BrandCode, s.Phone)).Status.Should().Be(IysConsentStatus.Ret);
        (await EventsAsync(s.RecipientId)).Should().HaveCount(2)
            .And.OnlyContain(e => e.EventType == IysConsentEventType.LocalRevoke);
    }

    [Fact]
    public async Task Bilinmeyen_kod_hicbir_sey_yazmaz()
    {
        var valid = await SeedAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var eventsBefore = await db.IysConsentEvents.CountAsync();
            var client = NewClient();

            foreach (var path in new[] { $"/ret/{SmsOptOutSeed.NewCode()}", "/ret/abc" })
            {
                var get = await client.GetAsync(path);
                get.StatusCode.Should().Be(HttpStatusCode.OK);
                var text = await TextAsync(get);
                text.Should().Contain("Bu bağlantı geçerli değil.");
                text.Should().Contain("iys.org.tr");
            }

            var post = await PressAsync(client, $"/ret/{SmsOptOutSeed.NewCode()}", tokenFrom: $"/ret/{valid.Code}");
            post.StatusCode.Should().Be(HttpStatusCode.OK);
            (await TextAsync(post)).Should().Contain("Bu bağlantı geçerli değil.");

            (await db.IysConsentEvents.CountAsync()).Should().Be(eventsBefore);
        }
    }

    [Fact]
    public async Task Baska_yayincinin_onayi_degismez()
    {
        var s = await SeedAsync();
        string otherBrand;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
            var other = await SmsOptOutSeed.LicenseAsync(db, accounts);
            otherBrand = other.BrandCode;
            await SmsOptOutSeed.ConsentAsync(db, otherBrand, s.Phone);
        }

        await PressAsync(NewClient(), $"/ret/{s.Code}");

        (await ConsentAsync(s.License.BrandCode, s.Phone)).Status.Should().Be(IysConsentStatus.Ret);
        (await ConsentAsync(otherBrand, s.Phone)).Status.Should().Be(
            IysConsentStatus.Onay, "kişi yalnız bu SMS'i gönderen yayıncıyı reddetti");
    }

    [Fact]
    public async Task Markasiz_lisans_IYS_sozu_vermez()
    {
        var s = await SeedAsync(verifiedAccount: false);

        var resp = await PressAsync(NewClient(), $"/ret/{s.Code}");

        var text = await TextAsync(resp);
        text.Should().Contain("Tamam. İsteğiniz kaydedildi. SMS izninizi İleti Yönetim Sistemi'nden (iys.org.tr) de geri çekmenizi öneririz.");
        text.Should().NotContain("3 iş günü", "doğrulanmış hesap yokken ret İYS'ye itilemez");
        (await EventsAsync(s.RecipientId)).Should().ContainSingle()
            .Which.ErrorCode.Should().Be("no-brand");
        (await RecipientAsync(s.RecipientId)).OptedOutAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Baslik_yoksa_gonderici_der()
    {
        var s = await SeedAsync(withSenderHeader: false);

        var resp = await NewClient().GetAsync($"/ret/{s.Code}");

        (await TextAsync(resp)).Should().Contain("Gönderici kampanya SMS'lerini almak istemiyorsanız");
    }

    [Fact]
    public async Task Ret_sonrasi_bekleyen_kampanya_alicisi_atlanir()
    {
        _factory.TenantSms.Clear();
        var s = await SeedAsync();
        Guid laterCampaignId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            laterCampaignId = (await SmsOptOutSeed.CampaignAsync(db, s.License, s.Phone)).CampaignId;
        }

        await PressAsync(NewClient(), $"/ret/{s.Code}");

        using (var scope = _factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SmsCampaignSendJob>().RunAsync(laterCampaignId);
            var r = await scope.ServiceProvider.GetRequiredService<LicenseDbContext>()
                .SmsCampaignRecipients.AsNoTracking().SingleAsync(x => x.CampaignId == laterCampaignId);
            r.Status.Should().Be("skipped");
            r.Error.Should().Be("iys-consent-not-onay");
        }
        _factory.TenantSms.Sent.Should().NotContain(m => m.Phone == s.Phone);
    }

    [Fact]
    public async Task Sayfa_noindex_ve_no_referrer_tasir()
    {
        var s = await SeedAsync();

        var html = await (await NewClient().GetAsync($"/ret/{s.Code}")).Content.ReadAsStringAsync();

        html.Should().Contain("<meta name=\"robots\" content=\"noindex\">");
        html.Should().Contain("<meta name=\"referrer\" content=\"no-referrer\">");
    }

    /// <summary>Hız sınırı kararının hangi politikayla verildiğini kaydeder
    /// (kalıp: <c>RateLimiterIdentityTests</c>).</summary>
    private sealed class ProbeFactory : ApiFactory
    {
        public ConcurrentBag<(string Policy, string Method)> Seen { get; } = new();

        protected override Action<string, HttpContext>? OnRateLimitPartition =>
            (policy, ctx) => Seen.Add((policy, ctx.Request.Method));
    }

    [Fact]
    public async Task Sayfa_sms_ret_politikasindan_gecer()
    {
        using var probe = new ProbeFactory();
        var s = await SeedAsync(probe);

        await PressAsync(NewClient(probe), $"/ret/{s.Code}");

        probe.Seen.Should().Contain(("sms-ret", "GET"));
        probe.Seen.Should().Contain(("sms-ret", "POST"));
    }
}
