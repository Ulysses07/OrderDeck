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
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Shopper;

/// <summary>
/// Yazım düzeltmesinin takma adı Shopper yollarında (spec 2026-12-22 §9 #3–5, §12; S5 kural 5). Düzeltmeden sonra T
/// (yanlış yazım) R'nin (gerçek hesap) kopyasıdır ve takma ad T'nin yazımını R'ye bağlar. Kişi uygulamaya yanlış yazımı
/// yeniden yazarsa takma adın hedefi R yedek adaydır: olağan adayların ardına eklenir, anahtarda asıl kayıt (eski yazımla
/// açılmış gerçek öbür hesap, silinmiş dahil) olsa da. Bağı yalnız telefon kanıtı (<c>PhoneProves</c>) kurar; olağan aday
/// da kanıtlanırsa o kazanır. Kanıt yoksa geçici satır açılmaz, bağ beklemede kalır; yeni Shopper'ın telefonu kayıtta
/// doğrulanmamıştır, OTP'den sonra R'ye bağlanır, eski yazımla gerçek başka bir hesap kayıttan önce ya da sonra doğmuş olsa
/// da (Görev 20: dar kuralda sonuç sıraya bağlıydı). Kaldır'dan sonra takma ad yedek olmaz, bugünkü yol koşar. Silinmiş R
/// de aday sayılır (yanlış yazım geri doğmaz); R sonradan birleştiyse bağ zincirin ucuna kurulur. Takma ad bakışı kapatma
/// anahtarından bağımsızdır (§9): testler anahtar kapalıyken koşar. Testler bağın iç durumunun yanında sızan ya da açılan
/// verinin kendisine (Siparişlerim) de bakar.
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

    private sealed record LoginRequest(string Phone, string Password);

    private sealed record OrderItem(Guid Id, string MessageText);

    private sealed record OrdersResponse(OrderItem[] Items, string? NextCursor);

    private sealed record SeededLicense(Guid LicenseId, string Code, Guid TenantId);

    /// <summary>Düzeltmeden sonraki hâl: <c>RealId</c> R'nin Id'si, <c>WrongId</c> kopyası T'nin, <c>OrderText</c> R'nin
    /// siparişinin metni (Siparişlerim'de aranır).</summary>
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

    /// <summary>Katılmanın takma ad yolu kanıt tutmazsa (spec §9 #4): telefonu R'ninkinden farklı, doğrulanmış Shopper eski
    /// yazımla katılır. Takma adın hedefi R aday sayılır: geçici satır açılmaz (yanlış yazım geri doğmaz), bağ beklemede
    /// kalır, R'nin siparişleri görünmez.</summary>
    [Fact]
    public async Task Kaniti_tutmayan_shopper_eski_yazimla_katilinca_gecici_satir_acilmaz_bag_beklemede()
    {
        var license = await SeedLicenseAsync();
        await SeedFixedAsync(license, TestPhone.NewE164());
        var (client, shopperId) = await VerifiedShopperAsync(TestPhone.NewE164());

        await JoinAsync(client, license.Code, WrongUsername);

        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0, "takma adın hedefi aday: yanlış yazım geri doğmaz");
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull("doğrulanmış telefon R'yi kanıtlamıyor");
        (await OrderTextsAsync(client, license.LicenseId)).Should().BeEmpty();
    }

    // ── Anahtarda asıl kayıt varken ────────────────────────────────────────────

    /// <summary>Düzeltmeden sonra eski yazımla ayrı bir asıl kayıt (X) açılmış: sohbette görülen gerçek bir hesap (S5 kural
    /// 1), telefonsuz. R'nin sahibi kendi telefonuyla ve eski yazımla kaydolur; telefonu doğrulanmamış olduğu için kayıt
    /// anında kanıt yoktur (kaydın kendi yolunu ayırt eden test aşağıda), X aday olduğu için geçici satır açılmaz. OTP'den
    /// sonra olağan aday X bağı kanıtlamaz; takma adın hedefi R yedek adaydır, doğrulanmış telefon onu kanıtlar: bağ R'ye
    /// kurulur, Siparişlerim R'nin siparişini gösterir.</summary>
    [Fact]
    public async Task Eski_yazimda_asil_kayit_varken_OTP_sonrasi_bag_takma_adla_R_ye_kurulur()
    {
        var phone = TestPhone.NewE164();
        var license = await SeedLicenseAsync();
        var pair = await SeedFixedAsync(license, phone);
        await SeedCanonicalAsync(license.LicenseId, WrongUsername, phone: null);
        var (client, shopperId) = await RegisterAsync(license.Code, phone, WrongUsername);
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0, "anahtarda aday var");
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull("kayıtta telefon doğrulanmadı: bağ beklemede");

        await VerifyPhoneAsync(client, phone);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(pair.RealId,
            "olağan aday X kanıtlanmadı; takma ad yedektir ve doğrulanmış telefon R'yi kanıtlıyor");
        (await OrderTextsAsync(client, license.LicenseId)).Should().ContainSingle()
            .Which.Should().Be(pair.OrderText, "Siparişlerim R'den okunur");
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    /// <summary>Görev 20'nin uçtan uca bulgusu (dar kuralda sonuç sıraya bağlıydı): R'nin sahibi eski yazımla kaydolur, bağ
    /// beklemede. OTP'den ÖNCE eski yazımla gerçek başka bir hesabın telefonsuz asıl kaydı (X) doğar (sohbet hesabı). Dar
    /// kuralda OTP X'i görür, takma ada bakmaz ve bağ R'ye hiç geçmezdi. Takma ad yedek olduğu için doğrulanmış telefon R'yi
    /// kanıtlar: bağ R'ye kurulur, siparişler görünür.</summary>
    [Fact]
    public async Task Kayittan_sonra_eski_yazimla_asil_kayit_dogsa_da_OTP_sonrasi_bag_R_ye_kurulur()
    {
        var phone = TestPhone.NewE164();
        var license = await SeedLicenseAsync();
        var pair = await SeedFixedAsync(license, phone);
        var (client, shopperId) = await RegisterAsync(license.Code, phone, WrongUsername);
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull("ön koşul: kayıtta bağ beklemede");
        await SeedCanonicalAsync(license.LicenseId, WrongUsername, phone: null);

        await VerifyPhoneAsync(client, phone);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(pair.RealId,
            "olağan aday X telefonsuz; takma ad yedeği R'yi doğrulanmış telefonla kanıtlar");
        (await OrderTextsAsync(client, license.LicenseId)).Should().ContainSingle().Which.Should().Be(pair.OrderText);
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    /// <summary>Eşitlikte olağan aday kazanır (S5 kural 5: önce olağan eşleşme): eski yazımın asıl kaydı X Shopper'ın
    /// telefonunu taşıyor, R de aynı telefonu. OTP'den sonra ikisi de kanıtlanır; olağan adaylar yedekten önce geldiği için bağ
    /// X'e kurulur, R'nin siparişleri açılmaz.</summary>
    [Fact]
    public async Task OTP_sonrasi_asil_kayit_ve_R_ayni_telefonu_tasiyorsa_olagan_kayit_kazanir()
    {
        var phone = TestPhone.NewE164();
        var license = await SeedLicenseAsync();
        await SeedFixedAsync(license, phone);
        var otherId = await SeedCanonicalAsync(license.LicenseId, WrongUsername, phone);
        var (client, shopperId) = await RegisterAsync(license.Code, phone, WrongUsername);

        await VerifyPhoneAsync(client, phone);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(otherId,
            "olağan eşleşme önce: takma ad yalnız yedektir");
        (await OrderTextsAsync(client, license.LicenseId)).Should().BeEmpty("R'nin siparişleri açılmaz");
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    /// <summary>Kaydın yolu (spec §9 #3) ayırt edici biçimde: telefonu doğrulanmış, var olan Shopper aynı telefon ve giriş
    /// sözcüğüyle ikinci bir lisansa kaydolur (kayıt Shopper'ı yeniden kullanır, kanıt kayıt anında vardır). O lisansta R
    /// Shopper'ın telefonunu taşıyor, eski yazımla telefonsuz bir asıl kayıt (X) da var. Olağan aday X kanıtlanmaz; takma ad
    /// yedektir: bağ kayıtta R'ye kurulur, Siparişlerim R'nin siparişini gösterir, geçici satır açılmaz.</summary>
    [Fact]
    public async Task Eski_yazimda_asil_kayit_varken_dogrulanmis_shopperin_kaydi_takma_adla_R_ye_baglanir()
    {
        var phone = TestPhone.NewE164();
        var phrase = $"kayit-{Guid.NewGuid():N}";
        var first = await SeedLicenseAsync();
        var (client, shopperId) = await RegisterAsync(first.Code, phone, $"u{Guid.NewGuid():N}", phrase);
        await VerifyPhoneAsync(client, phone);
        var license = await SeedLicenseAsync();
        var pair = await SeedFixedAsync(license, phone);
        await SeedCanonicalAsync(license.LicenseId, WrongUsername, phone: null);

        var (_, again) = await RegisterAsync(license.Code, phone, WrongUsername, phrase);

        again.Should().Be(shopperId, "ön koşul: kayıt var olan, doğrulanmış Shopper'ı yeniden kullandı");
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(pair.RealId,
            "olağan aday X kanıtlanmadı; takma ad yedeği R'yi kayıt anında kanıtlar");
        (await OrderTextsAsync(client, license.LicenseId)).Should().ContainSingle().Which.Should().Be(pair.OrderText);
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0, "anahtarda aday var");
    }

    /// <summary>Kaydın yolunda eşitlikte olağan aday kazanır (spec §9 #3, S5 kural 5): telefonu doğrulanmış, var olan Shopper
    /// aynı telefon ve giriş sözcüğüyle ikinci bir lisansa eski yazımla kaydolur (kanıt kayıt anında vardır). O lisansta R ve
    /// eski yazımın asıl kaydı X aynı telefonu, Shopper'ınkini taşır. İkisi de kanıtlanır; olağan adaylar yedekten önce
    /// geldiği için bağ kayıtta X'e kurulur, R'nin siparişleri açılmaz, geçici satır açılmaz.</summary>
    [Fact]
    public async Task Dogrulanmis_shopperin_kaydinda_asil_kayit_ve_R_ayni_telefonu_tasiyorsa_olagan_kayit_kazanir()
    {
        var phone = TestPhone.NewE164();
        var phrase = $"kayit-{Guid.NewGuid():N}";
        var first = await SeedLicenseAsync();
        var (client, shopperId) = await RegisterAsync(first.Code, phone, $"u{Guid.NewGuid():N}", phrase);
        await VerifyPhoneAsync(client, phone);
        var license = await SeedLicenseAsync();
        await SeedFixedAsync(license, phone);
        var otherId = await SeedCanonicalAsync(license.LicenseId, WrongUsername, phone);

        var (_, again) = await RegisterAsync(license.Code, phone, WrongUsername, phrase);

        again.Should().Be(shopperId, "ön koşul: kayıt var olan, doğrulanmış Shopper'ı yeniden kullandı");
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(otherId,
            "olağan eşleşme önce: takma ad yalnız yedektir");
        // Siparişlerim yalnız bağlı satırın kendi siparişlerini okur (kopya zinciri ya da grup yok); X'in siparişi yok.
        (await OrderTextsAsync(client, license.LicenseId)).Should().BeEmpty("R'nin siparişleri açılmaz");
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0, "anahtarda aday var");
    }

    /// <summary>Katılmada önce olağan eşleşme, sonra takma ad yedeği (spec §9 #4, S5 kural 5): doğrulanmış telefonu R'yi
    /// kanıtlayan Shopper eski yazımla katılır, eski yazımla bir asıl kayıt (X) da var. X'in telefonu Shopper'ınkiyse olağan
    /// eşleşme kazanır: bağ X'e kurulur, R'nin siparişleri açılmaz. X telefonsuzsa takma ad yedeği bağı R'ye kurar,
    /// Siparişlerim R'nin siparişini gösterir. İkisinde de geçici satır açılmaz.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Eski_yazimda_asil_kayit_varken_katilma_once_olagan_eslesmeyi_sonra_takma_adi_dener(bool otherHasPhone)
    {
        var phone = TestPhone.NewE164();
        var (client, shopperId) = await VerifiedShopperAsync(phone);
        var license = await SeedLicenseAsync();
        var pair = await SeedFixedAsync(license, phone);
        var otherId = await SeedCanonicalAsync(license.LicenseId, WrongUsername, otherHasPhone ? phone : null);

        await JoinAsync(client, license.Code, WrongUsername);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(otherHasPhone ? otherId : pair.RealId,
            "olağan eşleşme öbür kaydı kanıtlarsa o kazanır; kanıtlamazsa takma ad yedeği R'yi kanıtlar");
        var orders = await OrderTextsAsync(client, license.LicenseId);
        if (otherHasPhone) orders.Should().BeEmpty("R'nin siparişleri açılmaz");
        else orders.Should().ContainSingle().Which.Should().Be(pair.OrderText, "Siparişlerim R'den okunur");
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    /// <summary>Parola sıfırlamasında önce olağan eşleşme, sonra takma ad yedeği (spec §9 #5, S5 kural 5): telefonu R'yi
    /// kanıtlayan Shopper eski yazımla kaydolur, eski yazımla canlı bir asıl kayıt (X) da var. Telefon kayıtta doğrulanmadığı
    /// için bağ beklemede; Shopper OTP yerine parolasını SMS koduyla sıfırlar, sıfırlama telefonu doğrular ve bekleyen bağı
    /// bağlar (ResetPassword → bekleyen bağlar). X'in telefonu Shopper'ınkiyse olağan eşleşme kazanır: bağ X'e kurulur, R'nin
    /// siparişleri açılmaz. X telefonsuzsa takma ad yedeği bağı R'ye kurar, Siparişlerim R'nin siparişini gösterir. İkisinde
    /// de geçici satır açılmaz. Sıfırlama eski erişim anahtarını geçersiz kıldığı için Siparişlerim yeniden girişle okunur.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Eski_yazimda_asil_kayit_varken_sifirlama_once_olagan_eslesmeyi_sonra_takma_adi_dener(bool otherHasPhone)
    {
        var phone = TestPhone.NewE164();
        var license = await SeedLicenseAsync();
        var pair = await SeedFixedAsync(license, phone);
        var otherId = await SeedCanonicalAsync(license.LicenseId, WrongUsername, otherHasPhone ? phone : null);
        var (_, shopperId) = await RegisterAsync(license.Code, phone, WrongUsername);
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull(
            "ön koşul: kayıtta telefon doğrulanmadı, bağ beklemede");

        var phrase = await ResetViaSmsAsync(phone);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(otherHasPhone ? otherId : pair.RealId,
            "olağan eşleşme öbür kaydı kanıtlarsa o kazanır; kanıtlamazsa takma ad yedeği R'yi kanıtlar");
        var orders = await OrderTextsAsync(await LoginAsync(phone, phrase), license.LicenseId);
        if (otherHasPhone) orders.Should().BeEmpty("R'nin siparişleri açılmaz");
        else orders.Should().ContainSingle().Which.Should().Be(pair.OrderText, "Siparişlerim R'den okunur");
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    /// <summary>Kaldır'lanmış takma ad hiç yedek olmaz (S4, S5 kural 7): eski yazımla telefonsuz bir asıl kayıt (X) varken
    /// telefonu R'yi kanıtlayan Shopper eski yazımla katılır ya da kaydolup telefonunu doğrular. X bağı kanıtlamaz; takma ad
    /// kaldırıldığı için R aday değildir: bağ beklemede kalır, X aday olduğu için geçici satır açılmaz, R'nin siparişleri
    /// açılmaz.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Kaldirilmis_takma_adla_eski_yazimda_asil_kayit_varken_bag_beklemede_gecici_satir_yok(bool viaJoin)
    {
        var phone = TestPhone.NewE164();
        var license = await SeedLicenseAsync();
        await SeedFixedAsync(license, phone, aliasRemovedAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        await SeedCanonicalAsync(license.LicenseId, WrongUsername, phone: null);
        HttpClient client;
        Guid shopperId;
        if (viaJoin)
        {
            (client, shopperId) = await VerifiedShopperAsync(phone);
            await JoinAsync(client, license.Code, WrongUsername);
        }
        else
        {
            (client, shopperId) = await RegisterAsync(license.Code, phone, WrongUsername);
            await VerifyPhoneAsync(client, phone);
        }

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull(
            "kaldırılmış takma ad yedek değildir; olağan aday X kanıtlanmadı");
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0, "anahtarda aday var");
        (await OrderTextsAsync(client, license.LicenseId)).Should().BeEmpty("R'nin siparişleri açılmaz");
    }

    // ── Silinmiş ya da birleşmiş hedef ─────────────────────────────────────────

    /// <summary>Silinmiş R de aday sayılır (kayıt ve katılma silinmiş adayı dışlamaz; spec §9 #3): R KVKK ile silindikten sonra
    /// eski yazımla yapılan kayıt geçici satır açmaz, yanlış yazım geri doğmaz. Silinmiş kaydın telefonu boşaltılmıştır, bağ
    /// kurulmaz.</summary>
    [Fact]
    public async Task Silinmis_R_ye_hedefli_takma_adla_kayit_gecici_satir_acmaz()
    {
        var license = await SeedLicenseAsync();
        var realPhone = TestPhone.NewE164();
        var pair = await SeedFixedAsync(license, realPhone);
        await PurgeAsync(pair.RealId);

        var (_, shopperId) = await RegisterAsync(license.Code, realPhone, WrongUsername);

        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0, "silinmiş R aday: yanlış yazım geri doğmaz");
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull("silinmiş kayıt kanıtlanamaz");
    }

    /// <summary>Review Focus 5: düzeltmeden sonra R başka bir kayda (S) birleşti, zincir düzleşti (T → S); takma adın yazılı
    /// hedefi hâlâ R. OTP'den sonra bağ zincirin güncel ucuna, S'ye kurulur (telefonu Shopper'ınki); Siparişlerim S'nin
    /// siparişini (R'den taşınmış) gösterir.</summary>
    [Fact]
    public async Task R_S_ye_birlesince_OTP_sonrasi_bag_S_ye_kurulur()
    {
        var license = await SeedLicenseAsync();
        var phone = TestPhone.NewE164();
        var pair = await SeedFixedAsync(license, TestPhone.NewE164());
        var survivor = await SeedCanonicalAsync(license.LicenseId, $"ornek.hesap{Guid.NewGuid():N}", phone);
        await MergeIntoAsync(license, pair, survivor);
        var (client, shopperId) = await RegisterAsync(license.Code, phone, WrongUsername);

        await VerifyPhoneAsync(client, phone);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(survivor, "takma ad güncel asıl kaydı izler");
        (await OrderTextsAsync(client, license.LicenseId)).Should().ContainSingle()
            .Which.Should().Be(pair.OrderText, "Siparişlerim S'den okunur");
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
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

    /// <summary>Anahtarda yalnız KVKK ile silinmiş bir asıl kayıt (X, eski yazımla açılmış gerçek öbür hesap) varken (S5 kural
    /// 5): telefonu doğrulanmamış Shopper eski yazımla kaydolur (X aday: geçici satır yok, bağ beklemede). OTP yolunun olağan
    /// adayları silinmişleri almaz; takma ad anahtarda silinmiş asıl kayıt olsa da yedektir ve doğrulanmış telefon R'yi
    /// kanıtlar: bağ R'ye kurulur, siparişler görünür.</summary>
    [Fact]
    public async Task OTP_sonrasi_anahtarda_silinmis_asil_kayit_varken_bag_takma_adla_R_ye_kurulur()
    {
        var license = await SeedLicenseAsync();
        var phone = TestPhone.NewE164();
        var pair = await SeedFixedAsync(license, phone);
        await SeedPurgedCanonicalAsync(license.LicenseId, WrongUsername);
        var (client, shopperId) = await RegisterAsync(license.Code, phone, WrongUsername);
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0, "silinmiş X aday sayılır: geçici satır açılmaz");

        await VerifyPhoneAsync(client, phone);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(pair.RealId,
            "anahtarda silinmiş asıl kayıt olsa da takma ad yedektir, doğrulanmış telefon R'yi kanıtlıyor");
        (await OrderTextsAsync(client, license.LicenseId)).Should().ContainSingle().Which.Should().Be(pair.OrderText);
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    /// <summary>Aynı kural telefonu katılmadan önce ya da sonra doğrulanan Shopper için: eski yazımla katılınca silinmiş X aday
    /// sayılır (geçici satır yok). Telefon zaten doğrulanmışsa katılma bağı takma ad yedeğiyle R'ye kurar; doğrulanmamışsa bağ
    /// beklemede kalır ve bekleyen bağı bağlayan öbür yol, parola sıfırlaması (ResetPassword → bekleyen bağlar), onu R'ye kurar.
    /// Sonuç Shopper'ın telefonunu ne zaman doğruladığına bağlı değildir. Doğrulama veritabanında işaretlenir: OTP kodu harcansaydı
    /// sıfırlama kodu telefonun soğuma süresine takılırdı.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Anahtarda_silinmis_asil_kayit_varken_katilma_ya_da_sifirlama_bagi_R_ye_kurar(bool verifiedBeforeJoin)
    {
        var first = await SeedLicenseAsync();
        var license = await SeedLicenseAsync();
        var phone = TestPhone.NewE164();
        var pair = await SeedFixedAsync(license, phone);
        await SeedPurgedCanonicalAsync(license.LicenseId, WrongUsername);
        var (client, shopperId) = await RegisterAsync(first.Code, phone, $"u{Guid.NewGuid():N}");
        if (verifiedBeforeJoin) await MarkPhoneVerifiedAsync(shopperId);

        await JoinAsync(client, license.Code, WrongUsername);
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(verifiedBeforeJoin ? pair.RealId : (Guid?)null,
            "katılma silinmiş X'i aday sayar; doğrulanmış telefon takma ad yedeğiyle R'yi kanıtlar, doğrulanmamış bekler");
        await ResetViaSmsAsync(phone);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(pair.RealId,
            "sıfırlamanın bekleyen bağ bağlaması da takma ad yedeğini sorar");
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    // ── Okunduğunda kopyaya dönmüş hedef ───────────────────────────────────────

    /// <summary>
    /// Takma adın hedefi okunduğunda kopyadır (bütün dal düzeltmesi W8A madde 5, w7b W7C S1): takma ad okuması hedefi zincirle
    /// çözdükten sonra, hedefin kendi okumasından önce hedef başka bir kayda birleşirse (ikinci bir düzeltme ya da birleştirme
    /// işi) okunan satır kopyadır; süzgeçli okuma onu bulmaz, kayıt eski yazımla geçici satır açardı. Aynı durumu düzleşmemiş,
    /// <see cref="CustomerIdResolver.MaxHops"/>'tan uzun bir zincir de üretir (takma ad okuması bir kopyada durur); InMemory'de
    /// komut kancası olmadığı için test onu kurar. Hedef süzgeçsiz okunur ve kopyaysa bir kez daha çözülür: zincirin ucu (U)
    /// adaydır, geçici satır açılmaz, bağ beklemede kalır; OTP'den sonra telefonu U'yu kanıtlayan bağ U'ya kurulur.
    /// </summary>
    [Fact]
    public async Task Takma_adin_hedefi_okundugunda_kopyaysa_bir_kez_daha_cozulur_gecici_satir_acilmaz()
    {
        var license = await SeedLicenseAsync();
        var phone = TestPhone.NewE164();
        var pair = await SeedFixedAsync(license, TestPhone.NewE164());
        var end = await ChainAsync(license, pair.RealId, CustomerIdResolver.MaxHops + 1, phone);

        var (client, shopperId) = await RegisterAsync(license.Code, phone, WrongUsername);

        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0, "zincirin ucu aday: yanlış yazım geri doğmaz");
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull("telefon kayıtta doğrulanmadı: bağ beklemede");

        await VerifyPhoneAsync(client, phone);

        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().Be(end, "OTP'den sonra bağ zincirin ucuna kurulur");
        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0);
    }

    /// <summary>
    /// Hedef bir kez daha çözülünce de kopyada kalırsa (zincir iki kez <see cref="CustomerIdResolver.MaxHops"/>'tan uzun) takma
    /// adın isabeti yine "aday var" sayılır: doğrulanmış telefonla katılma eski yazımla geçici satır açmaz, bağ beklemede kalır
    /// (bağlanacak asıl kayıt okunamadı).
    /// </summary>
    [Fact]
    public async Task Takma_adin_hedefi_cozulemezse_aday_var_sayilir_katilma_gecici_satir_acmaz()
    {
        var license = await SeedLicenseAsync();
        var phone = TestPhone.NewE164();
        var pair = await SeedFixedAsync(license, TestPhone.NewE164());
        await ChainAsync(license, pair.RealId, 2 * CustomerIdResolver.MaxHops + 1, phone);
        var (client, shopperId) = await VerifiedShopperAsync(phone);

        await JoinAsync(client, license.Code, WrongUsername);

        (await ProvisionalCountAsync(license.LicenseId)).Should().Be(0, "takma adın isabeti var: yanlış yazım geri doğmaz");
        (await LinkTargetAsync(shopperId, license.LicenseId)).Should().BeNull("bağlanacak asıl kayıt okunamadı: bağ beklemede");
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
        SeededLicense license, string realPhone, DateTimeOffset? aliasRemovedAt = null)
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

    /// <summary>Satır KVKK ile silinir (silmenin projeksiyona yazdığı gibi: kişisel alanlar boşalır).</summary>
    private async Task PurgeAsync(Guid customerId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        (await db.WpfCustomerProjections.IgnoreQueryFilters().SingleAsync(p => p.Id == customerId))
            .MarkPurged(DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
    }

    /// <summary>Düzeltmeden sonra R, <paramref name="survivor"/>'a birleşir (birleştirme çekirdeğinin bıraktığı gibi): R'nin
    /// kişisel alanları boşalır, R ve T doğrudan S'yi gösterir (zincir düzleşir), R'nin siparişi S'ye taşınır. Takma adın
    /// yazılı hedefi R kalır.</summary>
    private async Task MergeIntoAsync(SeededLicense license, FixedPair pair, Guid survivor)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var rows = await db.WpfCustomerProjections.IgnoreQueryFilters()
            .Where(p => p.Id == pair.RealId || p.Id == pair.WrongId).ToListAsync();
        foreach (var row in rows)
        {
            row.ScrubPersonal();
            row.MergedIntoId = survivor;
        }
        foreach (var order in await db.Orders
                     .Where(o => o.LicenseId == license.LicenseId && o.CustomerId == pair.RealId.ToString("N")).ToListAsync())
            order.CustomerId = survivor.ToString("N");
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Düzleşmemiş kopya zinciri (yarışın izi): <paramref name="from"/>'dan başlayarak <paramref name="hops"/> adım; her ara kayıt
    /// bir sonrakinin kopyasıdır (kişisel alanları boş), uç asıl kayıttır ve telefonu <paramref name="endPhone"/>. Takma adın
    /// yazılı hedefi değişmez. Adlar üretilir; ucun Id'si.
    /// </summary>
    private async Task<Guid> ChainAsync(SeededLicense license, Guid from, int hops, string endPhone)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var now = DateTimeOffset.UtcNow;
        var previous = await db.WpfCustomerProjections.IgnoreQueryFilters().SingleAsync(p => p.Id == from);
        for (var hop = 1; hop <= hops; hop++)
        {
            var next = new WpfCustomerProjection
            {
                Id = Guid.NewGuid(), LicenseId = license.LicenseId, Platform = Platform,
                Username = $"ornek.zincir{Guid.NewGuid():N}", Phone = hop == hops ? endPhone : null, UpdatedAt = now,
            };
            db.WpfCustomerProjections.Add(next);
            previous.ScrubPersonal();
            previous.MergedIntoId = next.Id;
            previous = next;
        }
        await db.SaveChangesAsync();
        return previous.Id;
    }

    // ── Uçlar ──────────────────────────────────────────────────────────────────

    /// <summary>Kayıt; dönen istemci Shopper'ın erişim anahtarını taşır. Giriş sözcüğü verilmezse üretilir.</summary>
    private async Task<(HttpClient Client, Guid ShopperId)> RegisterAsync(
        string code, string phone, string username, string? phrase = null)
    {
        var client = _factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/v1/shopper/auth/register",
            new RegisterRequest(code, "Örnek Müşteri", phone, phrase ?? $"kayit-{Guid.NewGuid():N}", "Sivas", Platform,
                username));
        resp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = await resp.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
        return (client, auth.ShopperId);
    }

    /// <summary>Telefonu OTP ile doğrulanmış bir Shopper: kendi lisansında ilgisiz bir adla kaydolur ve doğrular.</summary>
    private async Task<(HttpClient Client, Guid ShopperId)> VerifiedShopperAsync(string phone)
    {
        var home = await SeedLicenseAsync();
        var (client, shopperId) = await RegisterAsync(home.Code, phone, $"u{Guid.NewGuid():N}");
        await VerifyPhoneAsync(client, phone);
        return (client, shopperId);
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

    /// <summary>Parola sıfırlaması (SMS kodu, sonra yeni parola, üretilmiş): bekleyen bağları da bağlamayı dener. Yeni giriş
    /// sözcüğünü döner: sıfırlama eski erişim anahtarlarını geçersiz kılar, sonraki okuma yeniden girişle yapılır.</summary>
    private async Task<string> ResetViaSmsAsync(string phone)
    {
        using var anonymous = _factory.CreateClient();
        (await anonymous.PostAsJsonAsync("/api/v1/shopper/auth/forgot-password", new ForgotRequest(phone)))
            .StatusCode.Should().Be(HttpStatusCode.Accepted);
        var code = Regex.Match(_factory.Sms.Sent.Last(m => m.Phone == phone).Text, @"\d{6}").Value;
        var phrase = $"yeni-{Guid.NewGuid():N}";
        (await anonymous.PostAsJsonAsync("/api/v1/shopper/auth/reset-password", new ResetRequest(phone, code, phrase)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        return phrase;
    }

    /// <summary>Giriş (telefon ve giriş sözcüğü); dönen istemci Shopper'ın yeni erişim anahtarını taşır.</summary>
    private async Task<HttpClient> LoginAsync(string phone, string phrase)
    {
        var client = _factory.CreateClient();
        var resp = await client.PostAsJsonAsync("/api/v1/shopper/auth/login", new LoginRequest(phone, phrase));
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var auth = await resp.Content.ReadFromJsonAsync<AuthResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
        return client;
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
