using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Iys;
using OrderDeck.LicenseServer.Services.Sms;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// Yayıncının bildirdiği SMS reddi: müşteri yayıncıya "SMS istemiyorum" dedi, yayıncı bunu
/// masaüstünde müşteri kartından girdi. Ret lisansın İYS markasına toplayıcı üzerinden yazılır
/// (push işi İYS'ye bildirir); kitle ve gönderim kapısı Status=Ret'i hemen eler.
///
/// <para>Uç yalnız RET yazar: onay yalnız toplama noktasında, kişinin kendi eylemiyle verilir
/// (§5.2b). InMemory burada yeterli — eşzamanlı aynı istek ve satır açma yarışı
/// <see cref="SmsRevocationRelationalTests"/>'te, gerçek SQL Server'da.</para>
/// </summary>
public sealed class SmsRevocationTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public SmsRevocationTests(ApiFactory factory) => _factory = factory;

    private sealed record Seed(HttpClient Client, Guid LicenseId, string? BrandCode);
    private sealed record RevocationResponse(string Outcome);
    private sealed record StatusResponse(bool Revoked, DateTimeOffset? RevokedAt);
    private sealed record PreviewResponse(int RecipientCount);

    private static string NewBrandCode() => Random.Shared.Next(100000, 999999).ToString();

    private async Task<Seed> SeedAsync(bool verifiedAccount = true)
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(),
            LicenseKey = $"LDK-RET-{Guid.NewGuid():N}",
            CustomerId = customerId,
            SkuCode = "STD",
            ActivationSlots = 1,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);

        string? brand = null;
        if (verifiedAccount)
        {
            brand = NewBrandCode();
            AddVerifiedAccount(scope, db, license.Id, brand);
        }

        await db.SaveChangesAsync();
        return new Seed(client, license.Id, brand);
    }

    private static void AddVerifiedAccount(IServiceScope scope, LicenseDbContext db, Guid licenseId, string brand)
    {
        var accounts = scope.ServiceProvider.GetRequiredService<NetgsmAccountService>();
        db.NetgsmAccounts.Add(new NetgsmAccount
        {
            Id = Guid.NewGuid(),
            LicenseId = licenseId,
            // Abone numarası üretilir (sabit değer gerçek bir aboneye ait olabilir) ve kolon sınırına sığar.
            UserCode = Random.Shared.NextInt64(8_500_000_000, 8_599_999_999).ToString(),
            PasswordProtected = accounts.ProtectPassword($"pw-{Guid.NewGuid():N}"),
            Header = "ORDERDECK",
            BrandCode = brand,
            Status = NetgsmAccountStatus.Verified,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
    }

    /// <summary>Markada İYS'ye bildirilmiş ve İYS'nin de onayladığı onay — kitlede olan kişi.</summary>
    private async Task AddConfirmedConsentAsync(string brand, string phone, DateTimeOffset consentAt)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.IysConsents.Add(new IysConsent
        {
            Id = Guid.NewGuid(),
            BrandCode = brand,
            ChannelType = "MESAJ",
            RecipientType = "BIREYSEL",
            Recipient = phone,
            Status = IysConsentStatus.Onay,
            LastVerifiedStatus = IysConsentStatus.Onay,
            LastVerifiedAt = consentAt,
            PushState = IysPushState.Confirmed,
            ConsentDate = consentAt,
            LastLocalEventAt = consentAt,
            SourceCode = "HS_WEB",
            CreatedAt = consentAt,
            UpdatedAt = consentAt,
        });
        await db.SaveChangesAsync();
    }

    private static string RevocationsUrl(Guid licenseId) => $"/api/v1/licenses/{licenseId}/sms-revocations";

    private static Task<HttpResponseMessage> PostRevocationAsync(
        HttpClient client, Guid licenseId, Guid requestId, string phone, DateTimeOffset? recordedAt = null)
        => client.PostAsJsonAsync(RevocationsUrl(licenseId), new { requestId, phone, recordedAt });

    private async Task<string> RevokeAsync(
        HttpClient client, Guid licenseId, Guid requestId, string phone, DateTimeOffset? recordedAt = null)
    {
        var resp = await PostRevocationAsync(client, licenseId, requestId, phone, recordedAt);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<RevocationResponse>())!.Outcome;
    }

    private async Task<StatusResponse> StatusAsync(HttpClient client, Guid licenseId, string phone)
    {
        var resp = await client.PostAsJsonAsync($"{RevocationsUrl(licenseId)}/status", new { phone });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<StatusResponse>())!;
    }

    private async Task<T> WithDbAsync<T>(Func<LicenseDbContext, Task<T>> read)
    {
        using var scope = _factory.Services.CreateScope();
        return await read(scope.ServiceProvider.GetRequiredService<LicenseDbContext>());
    }

    private Task<IysConsent?> RowAsync(string brand, string phone) => WithDbAsync(db => db.IysConsents
        .AsNoTracking()
        .SingleOrDefaultAsync(c => c.BrandCode == brand && c.Recipient == phone));

    private Task<List<IysConsentEvent>> EventsAsync(Guid licenseId, string phone) => WithDbAsync(db => db.IysConsentEvents
        .AsNoTracking()
        .Where(e => e.LicenseId == licenseId && e.Recipient == phone)
        .ToListAsync());

    [Fact]
    public async Task Ret_onayli_kisiyi_markada_rete_cevirir_ve_IYS_bildirimini_kuyruga_koyar()
    {
        var seed = await SeedAsync();
        var phone = TestPhone.NewE164();
        await AddConfirmedConsentAsync(seed.BrandCode!, phone, DateTimeOffset.UtcNow.AddDays(-10));
        var recordedAt = DateTimeOffset.UtcNow.AddMinutes(-5);

        var outcome = await RevokeAsync(seed.Client, seed.LicenseId, Guid.NewGuid(), phone, recordedAt);

        outcome.Should().Be("recorded");
        var row = await RowAsync(seed.BrandCode!, phone);
        row!.Status.Should().Be(IysConsentStatus.Ret);
        // Push işi RET'i İYS'ye bildirsin: doğrulanmış onayın Confirmed durumu yeni beyanı beklemeye alır.
        row.PushState.Should().Be(IysPushState.Pending);
        // Beyanın tarihi yayıncının girdiği an (çevrimdışı kuyrukta beklemiş olabilir), sunucu saati değil.
        row.LastLocalEventAt.Should().BeCloseTo(recordedAt, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Ret_sonrasi_kisi_toplu_SMS_kitlesinden_cikar()
    {
        var seed = await SeedAsync();
        var phone = TestPhone.NewE164();
        await AddConfirmedConsentAsync(seed.BrandCode!, phone, DateTimeOffset.UtcNow.AddDays(-10));

        async Task<int> AudienceAsync()
        {
            var resp = await seed.Client.PostAsJsonAsync(
                $"/api/v1/licenses/{seed.LicenseId}/sms-campaigns/preview", new { messageBody = "Merhaba" });
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            return (await resp.Content.ReadFromJsonAsync<PreviewResponse>())!.RecipientCount;
        }

        (await AudienceAsync()).Should().Be(1);
        await RevokeAsync(seed.Client, seed.LicenseId, Guid.NewGuid(), phone);
        (await AudienceAsync()).Should().Be(0, "yayıncının girdiği ret kitleden hemen çıkarmalı, İYS bildirimini beklemeden");
    }

    [Fact]
    public async Task Ispat_olayi_istek_kimligini_ve_markayi_tasir_IP_ve_tarayici_yazmaz()
    {
        var seed = await SeedAsync();
        var phone = TestPhone.NewE164();
        await AddConfirmedConsentAsync(seed.BrandCode!, phone, DateTimeOffset.UtcNow.AddDays(-10));
        var requestId = Guid.NewGuid();

        await RevokeAsync(seed.Client, seed.LicenseId, requestId, phone);

        var ev = (await EventsAsync(seed.LicenseId, phone)).Should().ContainSingle().Subject;
        ev.EventType.Should().Be(IysConsentEventType.LocalRevoke);
        ev.Status.Should().Be(IysConsentStatus.Ret);
        ev.BrandCode.Should().Be(seed.BrandCode);
        ev.SourceTable.Should().Be("DesktopSmsRevocation");
        ev.SourceId.Should().Be(requestId);
        ev.ErrorCode.Should().BeNull();
        // Beyan yayıncının; IP ve tarayıcı alıcının cihazı değil, yayıncının bilgisayarı olurdu.
        ev.ProofIp.Should().BeNull();
        ev.ProofUserAgent.Should().BeNull();
    }

    [Fact]
    public async Task Ayni_istek_ikinci_kez_gelince_yeni_olay_yazilmaz()
    {
        var seed = await SeedAsync();
        var phone = TestPhone.NewE164();
        await AddConfirmedConsentAsync(seed.BrandCode!, phone, DateTimeOffset.UtcNow.AddDays(-10));
        var requestId = Guid.NewGuid();

        (await RevokeAsync(seed.Client, seed.LicenseId, requestId, phone)).Should().Be("recorded");
        (await RevokeAsync(seed.Client, seed.LicenseId, requestId, phone)).Should().Be("already-recorded");

        (await EventsAsync(seed.LicenseId, phone)).Should().ContainSingle(
            "yanıtı kaybolan isteğin tekrarı ispat geçmişini çoğaltmamalı");
    }

    [Fact]
    public async Task Uc_onay_yazamaz_govdedeki_onay_alani_yok_sayilir()
    {
        var seed = await SeedAsync();
        var phone = TestPhone.NewE164();

        var resp = await seed.Client.PostAsJsonAsync(RevocationsUrl(seed.LicenseId),
            new { requestId = Guid.NewGuid(), phone, consented = true, smsConsent = true, status = "Onay" });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var row = await RowAsync(seed.BrandCode!, phone);
        row!.Status.Should().Be(IysConsentStatus.Ret, "masaüstünden onay verilemez; onay kişinin kendi eylemiyle gelir");
    }

    [Fact]
    public async Task Ileri_tarihli_kayit_ani_sunucu_saatine_kirpilir()
    {
        var seed = await SeedAsync();
        var phone = TestPhone.NewE164();

        await RevokeAsync(seed.Client, seed.LicenseId, Guid.NewGuid(), phone, DateTimeOffset.UtcNow.AddDays(2));
        var after = DateTimeOffset.UtcNow;

        // İleri saatli bilgisayarın damgası satıra geçseydi, o saat gelene kadar kişinin kendi
        // verdiği yeni onay "daha eski" sayılıp yok sayılırdı.
        var row = await RowAsync(seed.BrandCode!, phone);
        row!.LastLocalEventAt.Should().BeOnOrBefore(after);
        (await EventsAsync(seed.LicenseId, phone)).Single().OccurredAt.Should().BeOnOrBefore(after);
    }

    [Fact]
    public async Task Kisinin_sonradan_verdigi_onay_gec_gelen_eski_retle_ezilmez()
    {
        var seed = await SeedAsync();
        var phone = TestPhone.NewE164();
        // Çevrimdışı bilgisayarda dün girilen ret bugün ulaşıyor; kişi arada formdan yeniden onay vermiş.
        await AddConfirmedConsentAsync(seed.BrandCode!, phone, DateTimeOffset.UtcNow.AddHours(-1));

        await RevokeAsync(seed.Client, seed.LicenseId, Guid.NewGuid(), phone, DateTimeOffset.UtcNow.AddDays(-1));

        var row = await RowAsync(seed.BrandCode!, phone);
        row!.Status.Should().Be(IysConsentStatus.Onay);
        (await EventsAsync(seed.LicenseId, phone)).Should().ContainSingle(
            "ret beyanı ispat olarak yine yazılır; yalnız durumu değiştirmez");
    }

    [Fact]
    public async Task Markasiz_lisansta_ret_saklanir_ve_hesap_dogrulaninca_uygulanir()
    {
        var seed = await SeedAsync(verifiedAccount: false);
        var phone = TestPhone.NewE164();

        (await RevokeAsync(seed.Client, seed.LicenseId, Guid.NewGuid(), phone)).Should().Be("no-brand");
        (await EventsAsync(seed.LicenseId, phone)).Single().ErrorCode.Should().Be("no-brand");

        // Hesap doğrulanınca oynatma (PUT hesabın kaydıyla aynı SaveChanges) reddi markaya uygular.
        var brand = NewBrandCode();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            AddVerifiedAccount(scope, db, seed.LicenseId, brand);
            await scope.ServiceProvider.GetRequiredService<IysConsentCollector>()
                .StageReplayNoBrandEventsAsync(seed.LicenseId, brand);
            await db.SaveChangesAsync();
        }

        (await RowAsync(brand, phone))!.Status.Should().Be(IysConsentStatus.Ret);
    }

    [Fact]
    public async Task Gecersiz_numara_satir_acmaz_ama_olay_yazar()
    {
        var seed = await SeedAsync();
        var landline = TestPhone.Digits(7);

        (await RevokeAsync(seed.Client, seed.LicenseId, Guid.NewGuid(), landline)).Should().Be("invalid-phone");

        (await WithDbAsync(db => db.IysConsents.CountAsync(c => c.BrandCode == seed.BrandCode))).Should().Be(0);
        (await EventsAsync(seed.LicenseId, landline)).Single().ErrorCode.Should().Be("invalid-phone");
    }

    [Fact]
    public async Task Baska_yayincinin_lisansina_ret_yazilamaz()
    {
        var owner = await SeedAsync();
        var intruder = await SeedAsync();
        var phone = TestPhone.NewE164();

        var resp = await PostRevocationAsync(intruder.Client, owner.LicenseId, Guid.NewGuid(), phone);

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await EventsAsync(owner.LicenseId, phone)).Should().BeEmpty();
    }

    [Fact]
    public async Task Istek_kimligi_olmayan_istek_400()
    {
        var seed = await SeedAsync();
        var phone = TestPhone.NewE164();

        var resp = await seed.Client.PostAsJsonAsync(RevocationsUrl(seed.LicenseId), new { phone });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await EventsAsync(seed.LicenseId, phone)).Should().BeEmpty();
    }

    [Fact]
    public async Task Durum_ret_sonrasi_reddi_ve_beyan_anini_doner()
    {
        var seed = await SeedAsync();
        var phone = TestPhone.NewE164();
        await AddConfirmedConsentAsync(seed.BrandCode!, phone, DateTimeOffset.UtcNow.AddDays(-10));
        var recordedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        (await StatusAsync(seed.Client, seed.LicenseId, phone)).Revoked.Should().BeFalse();

        await RevokeAsync(seed.Client, seed.LicenseId, Guid.NewGuid(), phone, recordedAt);

        var status = await StatusAsync(seed.Client, seed.LicenseId, phone);
        status.Revoked.Should().BeTrue();
        status.RevokedAt.Should().BeCloseTo(recordedAt, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Durum_markada_kaydi_olmayan_numarada_ret_yok()
    {
        var seed = await SeedAsync();

        (await StatusAsync(seed.Client, seed.LicenseId, TestPhone.NewE164())).Revoked.Should().BeFalse();
    }

    [Fact]
    public async Task Durum_markasiz_lisansta_bekleyen_reddi_gorur()
    {
        var seed = await SeedAsync(verifiedAccount: false);
        var phone = TestPhone.NewE164();

        await RevokeAsync(seed.Client, seed.LicenseId, Guid.NewGuid(), phone);

        (await StatusAsync(seed.Client, seed.LicenseId, phone)).Revoked.Should().BeTrue(
            "hesap doğrulanınca uygulanacak ret de kartta görünmeli, yoksa yayıncı onu yeniden girer");
    }

    [Fact]
    public async Task Durum_baska_yayincinin_lisansinda_404()
    {
        var owner = await SeedAsync();
        var intruder = await SeedAsync();

        var resp = await intruder.Client.PostAsJsonAsync(
            $"{RevocationsUrl(owner.LicenseId)}/status", new { phone = TestPhone.NewE164() });

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
