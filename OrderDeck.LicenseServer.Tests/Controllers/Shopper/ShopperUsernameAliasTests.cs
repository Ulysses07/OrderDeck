using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Shopper;

/// <summary>
/// Yazım düzeltmesinin takma adı Shopper yollarında (spec 2026-12-22 §9 #3–5, §12; S5 kural 5). Düzeltmeden sonra T
/// (yanlış yazım) R'nin (gerçek hesap) kopyasıdır ve takma ad T'nin yazımını R'ye bağlar. Kişi uygulamaya yanlış yazımı
/// yeniden yazarsa ve anahtarda asıl kayıt yoksa takma adın hedefi R adaydır: bağı yalnız R'ye karşı telefon kanıtı
/// (<c>PhoneProves</c>) kurar. Kanıt yoksa geçici satır açılmaz, bağ beklemede kalır; yeni Shopper'ın telefonu kayıtta
/// doğrulanmamıştır, OTP'den sonra R'ye bağlanır. Anahtarda asıl kayıt varsa (gerçek öbür hesap) takma ada hiç bakılmaz;
/// Kaldır'dan sonra bugünkü yol koşar. Takma ad bakışı kapatma anahtarından bağımsızdır (§9): testler anahtar kapalıyken
/// koşar. Testler bağın iç durumunun yanında sızan ya da açılan verinin kendisine (Siparişlerim) de bakar.
/// </summary>
public sealed class ShopperUsernameAliasTests : IClassFixture<ApiFactory>
{
    private const string Platform = "instagram";
    private const string RealUsername = "ornek_hesap";
    private const string WrongUsername = "ornekhesap";

    private readonly ApiFactory _factory;

    public ShopperUsernameAliasTests(ApiFactory factory)
    {
        _factory = factory;
        factory.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("takma ad bakışı kapatma anahtarından bağımsızdır; testler anahtar kapalıyken koşar");
    }

    // ── İstek ve yanıt gövdeleri (uçların sözleşmesinden yalnız okunanlar) ─────

    private sealed record RegisterRequest(
        string BroadcasterCode, string FullName, string Phone, string Password,
        string Address, string Platform, string Username);

    private sealed record AuthResponse(string AccessToken, Guid ShopperId);

    private sealed record JoinRequest(string BroadcasterCode, string Platform, string Username);

    private sealed record ConfirmPhoneRequest(string Code);

    private sealed record ForgotRequest(string Phone);

    private sealed record ResetRequest(string Phone, string Code, string NewPassword);

    private sealed record OrderItem(Guid Id, string MessageText);

    private sealed record OrdersResponse(OrderItem[] Items, string? NextCursor);

    private sealed record SeededLicense(Guid LicenseId, string Code, Guid TenantId);

    /// <summary>Düzeltmeden sonraki hâl: <c>RealId</c> R'nin Id'si, <c>OrderText</c> onun siparişinin metni (Siparişlerim'de
    /// aranır).</summary>
    private sealed record FixedPair(Guid RealId, Guid WrongId, string OrderText);

    // ── Kayıt ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Eski_yazimla_kayit_gecici_satir_acmaz_bag_beklemede_kalir()
    {
        var license = await SeedLicenseAsync();
        var realPhone = TestPhone.NewE164();
        await SeedFixedAsync(license, realPhone);

        // R'nin sahibi kendi telefonuyla ama eski yazımla kaydolur; telefonu henüz doğrulanmadı.
        var (_, shopperId) = await RegisterAsync(license.Code, realPhone, WrongUsername);

        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0,
            "takma adın hedefi R aday sayılır: yanlış yazım geçici satır olarak geri doğmaz");
        (await ProjectionCountAsync(license.LicenseId)).Should().Be(2, "yalnız R ve kopyası T");
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull(
            "kayıtta telefon doğrulanmamıştır: kanıt yok, bağ beklemede");
    }

    // ── OTP sonrası bağlama ────────────────────────────────────────────────────

    [Fact]
    public async Task OTP_sonrasi_telefon_R_yi_kanitlarsa_bag_R_ye_kurulur_siparisler_gorunur()
    {
        var license = await SeedLicenseAsync();
        var realPhone = TestPhone.NewE164();
        var pair = await SeedFixedAsync(license, realPhone);
        var (client, shopperId) = await RegisterAsync(license.Code, realPhone, WrongUsername);
        (await OrderTextsAsync(client, license.LicenseId)).Should().BeEmpty("doğrulamadan önce bağ beklemede");

        await VerifyPhoneAsync(client, realPhone);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(pair.RealId);
        (await OrderTextsAsync(client, license.LicenseId)).Should().ContainSingle()
            .Which.Should().Be(pair.OrderText, "Siparişlerim R'den okunur");
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    [Fact]
    public async Task OTP_sonrasi_telefon_farkliysa_beklemede_kalir()
    {
        var license = await SeedLicenseAsync();
        await SeedFixedAsync(license, TestPhone.NewE164());
        var shopperPhone = TestPhone.NewE164();
        var (client, shopperId) = await RegisterAsync(license.Code, shopperPhone, WrongUsername);

        await VerifyPhoneAsync(client, shopperPhone);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull(
            "doğrulanmış telefon R'ninkine eşit değil: eski yazımı bilen başkası R'nin verisini açamaz");
        (await OrderTextsAsync(client, license.LicenseId)).Should().BeEmpty();
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    // ── Katılma ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Dogrulanmis_shopper_eski_yazimla_katilinca_R_ye_baglanir()
    {
        var first = await SeedLicenseAsync();
        var license = await SeedLicenseAsync();
        var phone = TestPhone.NewE164();
        var pair = await SeedFixedAsync(license, phone);
        var (client, shopperId) = await RegisterAsync(first.Code, phone, $"u{Guid.NewGuid():N}");
        await VerifyPhoneAsync(client, phone);

        await JoinAsync(client, license.Code, WrongUsername);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(pair.RealId);
        (await OrderTextsAsync(client, license.LicenseId)).Should().ContainSingle().Which.Should().Be(pair.OrderText);
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    // ── Anahtarda asıl kayıt varken ────────────────────────────────────────────

    /// <summary>Düzeltmeden sonra eski yazımla ayrı bir asıl kayıt açılmış: sohbette görülen gerçek bir hesap (S5 kural
    /// 1). Shopper'ın doğrulanmış telefonu R'yi kanıtlasa da kayıt, OTP ve katılma olağan eşleşmeyi koşar ve takma ada
    /// bakmaz: bağ öbür kayda kanıtla kurulur ya da beklemede kalır, R'ye hiç gitmez.</summary>
    [Fact]
    public async Task Eski_yazimda_asil_kayit_varken_olagan_eslesme_kosar()
    {
        var phone = TestPhone.NewE164();

        // Kayıt ve OTP: öbür kaydın telefonu yok.
        var registered = await SeedLicenseAsync();
        await SeedFixedAsync(registered, phone);
        await SeedCanonicalAsync(registered.LicenseId, WrongUsername, phone: null);
        var (client, shopperId) = await RegisterAsync(registered.Code, phone, WrongUsername);
        (await ProvisionalCountAsync(registered.LicenseId)).Should().Be(0, "anahtarda aday var");
        await VerifyPhoneAsync(client, phone);
        (await LinkTargetAsync(shopperId, registered.LicenseId)).Should().BeNull(
            "telefon R'yi kanıtlasa da anahtarda asıl kayıt var: takma ada bakılmaz");
        (await OrderTextsAsync(client, registered.LicenseId)).Should().BeEmpty();

        // Katılma: öbür kaydın telefonu yok.
        var joinedPending = await SeedLicenseAsync();
        await SeedFixedAsync(joinedPending, phone);
        await SeedCanonicalAsync(joinedPending.LicenseId, WrongUsername, phone: null);
        await JoinAsync(client, joinedPending.Code, WrongUsername);
        (await LinkTargetAsync(shopperId, joinedPending.LicenseId)).Should().BeNull();
        (await ProvisionalCountAsync(joinedPending.LicenseId)).Should().Be(0);

        // Katılma: öbür kaydın telefonu da Shopper'ınki.
        var joinedOther = await SeedLicenseAsync();
        await SeedFixedAsync(joinedOther, phone);
        var otherId = await SeedCanonicalAsync(joinedOther.LicenseId, WrongUsername, phone);
        await JoinAsync(client, joinedOther.Code, WrongUsername);
        (await LinkTargetAsync(shopperId, joinedOther.LicenseId)).Should().Be(otherId, "olağan eşleşme öbür kaydı kanıtlar");
    }

    // ── Kaldır ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Kaldirdan_sonra_eski_yazimla_kayit_bugunku_gibi_gecici_satir_acar()
    {
        var license = await SeedLicenseAsync();
        var realPhone = TestPhone.NewE164();
        await SeedFixedAsync(license, realPhone, aliasRemovedAt: DateTimeOffset.UtcNow.AddMinutes(-5));

        var (_, shopperId) = await RegisterAsync(license.Code, realPhone, WrongUsername);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var provisional = await db.WpfCustomerProjections.AsNoTracking()
            .SingleAsync(p => p.LicenseId == license.LicenseId && p.CreatedByShopper);
        provisional.Username.Should().Be(WrongUsername);
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(provisional.Id,
            "Kaldır yeni kaynakların takma adla bağlanmasını durdurur: bugünkü gibi kişinin kendi beyanıyla geçici satır");
    }

    // ── Anahtarda yalnız silinmiş asıl kayıt varken ────────────────────────────

    /// <summary>"Anahtarda asıl kayıt var" dört yolda tek tanımdır ve KVKK ile silinmiş asıl kaydı da sayar (S5 kural 5): eski
    /// yazımla açılmış gerçek öbür hesap (X) silinmiş olsa da takma ada bakılmaz. Telefonu doğrulanmamış Shopper eski yazımla
    /// kaydolur (X aday: geçici satır yok, bağ beklemede); OTP'den sonra da bağ beklemede kalır, doğrulanmış telefonu R'yi kanıtlasa
    /// da R'ye gitmez. OTP yolunun olağan adayları silinmişleri almaz; takma ad kapısı onlardan bağımsız varlığa bakar.</summary>
    [Fact]
    public async Task OTP_sonrasi_anahtarda_silinmis_asil_kayit_varken_takma_ada_bakilmaz()
    {
        var license = await SeedLicenseAsync();
        var phone = TestPhone.NewE164();
        await SeedFixedAsync(license, phone);
        await SeedPurgedCanonicalAsync(license.LicenseId, WrongUsername);
        var (client, shopperId) = await RegisterAsync(license.Code, phone, WrongUsername);
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0, "silinmiş X aday sayılır: geçici satır açılmaz");

        await VerifyPhoneAsync(client, phone);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull(
            "anahtarda silinmiş asıl kayıt var: OTP yolu da takma ada bakmaz, bağ beklemede");
        (await OrderTextsAsync(client, license.LicenseId)).Should().BeEmpty("R'nin siparişleri açılmaz");
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    /// <summary>Aynı kural telefonu ZATEN doğrulanmış Shopper için: eski yazımla katılınca silinmiş X aday sayılır, bağ
    /// beklemede kalır; bekleyen bağı bağlayan öbür yol (parola sıfırlaması, ResetPassword → bekleyen bağlar) da takma ada bakmaz.
    /// Sonuç Shopper'ın telefonunu ne zaman doğruladığına bağlı değildir. Doğrulama veritabanında işaretlenir: OTP kodu harcansaydı
    /// sıfırlama kodu telefonun soğuma süresine takılırdı.</summary>
    [Fact]
    public async Task Dogrulanmis_shopper_anahtarda_silinmis_asil_kayit_varken_sifirlamada_da_beklemede_kalir()
    {
        var first = await SeedLicenseAsync();
        var license = await SeedLicenseAsync();
        var phone = TestPhone.NewE164();
        await SeedFixedAsync(license, phone);
        await SeedPurgedCanonicalAsync(license.LicenseId, WrongUsername);
        var (client, shopperId) = await RegisterAsync(first.Code, phone, $"u{Guid.NewGuid():N}");
        await MarkPhoneVerifiedAsync(shopperId);

        await JoinAsync(client, license.Code, WrongUsername);
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull("katılma silinmiş X'i aday sayar");
        await ResetViaSmsAsync(phone);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull(
            "anahtarda silinmiş asıl kayıt var: sıfırlamanın bağlaması da takma ada bakmaz");
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    // ── Tohum ──────────────────────────────────────────────────────────────────

    /// <summary>Yayıncı (kiracı) ve lisansı; kod Shopper'ın kayıt ve katılma kapısıdır.</summary>
    private async Task<SeededLicense> SeedLicenseAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var tenant = new Customer
        {
            Id = Guid.NewGuid(),
            Email = $"alias-{Guid.NewGuid():N}@x.test",
            Name = "Yayinci-" + Guid.NewGuid().ToString("N")[..6],
            CreatedAt = now,
        };
        var code = "alias-" + Guid.NewGuid().ToString("N")[..8];
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = tenant.Id, SkuCode = "STD", IssuedAt = now, ExpiresAt = now.AddYears(1),
            LicenseKey = $"key-{Guid.NewGuid():N}", ShopperCode = code, ShopperCodeUpdatedAt = now,
        };
        db.Customers.Add(tenant);
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return new SeededLicense(license.Id, code, tenant.Id);
    }

    /// <summary>Düzeltmeden sonraki hâl: R asıl kayıt (telefon, sipariş), T onun kopyası (kişisel alanları boş, adı ve
    /// anahtarı yerinde), takma ad T'nin yazımını R'ye bağlar. <paramref name="aliasRemovedAt"/> doluysa takma ad
    /// kaldırılmıştır.</summary>
    private async Task<FixedPair> SeedFixedAsync(
        SeededLicense license, string? realPhone, DateTimeOffset? aliasRemovedAt = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var real = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.LicenseId, Platform = Platform, Username = RealUsername,
            FullName = "Örnek Müşteri", Phone = realPhone, UpdatedAt = now,
        };
        var wrong = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = license.LicenseId, Platform = Platform, Username = WrongUsername,
            MergedIntoId = real.Id, UpdatedAt = now,
        };
        var orderText = $"siparis-{Guid.NewGuid():N}";
        db.WpfCustomerProjections.AddRange(real, wrong);
        db.Orders.Add(new Order
        {
            Id = Guid.NewGuid(), LicenseId = license.LicenseId, CustomerId = real.Id.ToString("N"), Platform = Platform,
            Username = RealUsername, MessageText = orderText, Price = 150m, AddedAt = now, UpdatedAt = now,
        });
        db.CustomerUsernameAliases.Add(new CustomerUsernameAlias
        {
            Id = Guid.NewGuid(), LicenseId = license.LicenseId, Platform = Platform, Username = WrongUsername,
            SourceCustomerId = wrong.Id, TargetCustomerId = real.Id, CreatedAt = now.AddMinutes(-10),
            CreatedByCustomerId = license.TenantId, RemovedAt = aliasRemovedAt,
        });
        await db.SaveChangesAsync();
        return new FixedPair(real.Id, wrong.Id, orderText);
    }

    /// <summary>Lisansta bağımsız bir asıl kayıt (ör. düzeltmeden sonra sohbetten açılan eski yazımlı hesap).</summary>
    private async Task<Guid> SeedCanonicalAsync(Guid licenseId, string username, string? phone)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var id = Guid.NewGuid();
        db.WpfCustomerProjections.Add(new WpfCustomerProjection
        {
            Id = id, LicenseId = licenseId, Platform = Platform, Username = username, Phone = phone,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Lisansta eski yazımla açılmış, sonra KVKK ile silinmiş bağımsız bir asıl kayıt (X): kişisel alanları boş,
    /// adı ve anahtarı yerinde.</summary>
    private async Task SeedPurgedCanonicalAsync(Guid licenseId, string username)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var row = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Platform = Platform, Username = username,
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2),
        };
        row.MarkPurged(DateTimeOffset.UtcNow.AddDays(-1));
        db.WpfCustomerProjections.Add(row);
        await db.SaveChangesAsync();
    }

    // ── Uçlar ──────────────────────────────────────────────────────────────────

    /// <summary>Kayıt; dönen istemci Shopper'ın erişim anahtarını taşır.</summary>
    private async Task<(HttpClient Client, Guid ShopperId)> RegisterAsync(string code, string phone, string username)
    {
        var client = _factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/v1/shopper/auth/register",
            new RegisterRequest(code, "Örnek Müşteri", phone, $"kayit-{Guid.NewGuid():N}", "Sivas", Platform, username));
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = await resp.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
        return (client, auth.ShopperId);
    }

    private async Task VerifyPhoneAsync(HttpClient client, string phone)
    {
        (await client.PostAsync("/api/v1/shopper/auth/phone-verification/request", null))
            .StatusCode.Should().Be(HttpStatusCode.Accepted);
        var otp = Regex.Match(_factory.Sms.Sent.Last(m => m.Phone == phone).Text, @"\d{6}").Value;
        (await client.PostAsJsonAsync("/api/v1/shopper/auth/phone-verification/confirm", new ConfirmPhoneRequest(otp)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private static async Task JoinAsync(HttpClient client, string code, string username)
    {
        (await client.PostAsJsonAsync("/api/v1/shopper/broadcasters/join", new JoinRequest(code, Platform, username)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>Telefonu doğrulanmış Shopper: doğrulama anı veritabanına yazılır (OTP kodu harcanmaz).</summary>
    private async Task MarkPhoneVerifiedAsync(Guid shopperId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var shopper = await db.Shoppers.SingleAsync(s => s.Id == shopperId);
        shopper.PhoneVerifiedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
    }

    /// <summary>Parola sıfırlaması (SMS kodu, sonra yeni parola, üretilmiş): bekleyen bağları da bağlamayı dener.</summary>
    private async Task ResetViaSmsAsync(string phone)
    {
        using var anonymous = _factory.CreateClient();
        (await anonymous.PostAsJsonAsync("/api/v1/shopper/auth/forgot-password", new ForgotRequest(phone)))
            .StatusCode.Should().Be(HttpStatusCode.Accepted);
        var code = Regex.Match(_factory.Sms.Sent.Last(m => m.Phone == phone).Text, @"\d{6}").Value;
        (await anonymous.PostAsJsonAsync("/api/v1/shopper/auth/reset-password",
                new ResetRequest(phone, code, $"yeni-{Guid.NewGuid():N}")))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary>Siparişlerim: Shopper'ın o lisansta gördüğü siparişlerin metinleri.</summary>
    private static async Task<string[]> OrderTextsAsync(HttpClient client, Guid licenseId)
    {
        var resp = await client.GetAsync($"/api/v1/shopper/broadcasters/{licenseId}/orders");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<OrdersResponse>();
        return body!.Items.Select(i => i.MessageText).ToArray();
    }

    // ── Okuma ──────────────────────────────────────────────────────────────────

    private async Task<Guid?> LinkTargetAsync(Guid shopperId, Guid licenseId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return (await db.ShopperBroadcasterLinks.AsNoTracking()
            .SingleAsync(l => l.ShopperId == shopperId && l.LicenseId == licenseId && l.LeftAt == null)).WpfCustomerId;
    }

    /// <summary>Lisansta Shopper'ın açtığı geçici satırlar, kopyalar dahil.</summary>
    private async Task<int> ProvisionalCountAsync(Guid licenseId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.WpfCustomerProjections.IgnoreQueryFilters()
            .CountAsync(p => p.LicenseId == licenseId && p.CreatedByShopper);
    }

    private async Task<int> ProjectionCountAsync(Guid licenseId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        return await db.WpfCustomerProjections.IgnoreQueryFilters().CountAsync(p => p.LicenseId == licenseId);
    }
}
