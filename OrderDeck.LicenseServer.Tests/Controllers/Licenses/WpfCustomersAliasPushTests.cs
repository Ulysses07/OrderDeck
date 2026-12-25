using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Licenses;

/// <summary>
/// Senkron itişinin takma ad yedeği (yazım düzeltmesi spec 2026-12-22 §9 #1–#2, §11; plan Görev 9). Düzeltme T'yi R'nin
/// kopyası yapar ve T'nin yazımını kalıcı takma ad olarak R'ye bağlar. İtişte yeni bir Id'nin kimliğinin asıl kaydı yoksa:
/// <list type="bullet">
/// <item>anahtar etkin bir takma adsa ve itilen satırın telefonu dolu ve takma adın GÜNCEL hedefinin telefonuna eşitse
/// satır yeni asıl kayıt açmaz, R'nin kopyası olur ve yönlendirme döner (S5 kural 4); telefon boş ya da farklıysa, R'nin
/// telefonu boşsa ya da takma ad kaldırılmışsa olağan yeni asıl kayıt;</item>
/// <item>bekleyen Shopper bağı, takma adın hedefi bu partide itildiyse, yalnız R'ye karşı telefon kanıtıyla
/// (<c>PhoneProves</c>) bağlanır (§9 #2, S5 kural 5). R olağan eşleşmenin yedeğidir: bağın anahtarında asıl kayıt (gerçek
/// öbür hesap, silinmiş dahil) olsa da sorulur, ama o anahtarın canlı asıl kaydı bağı telefonla kanıtlıyorsa bağ R'ye
/// kurulmaz (olağan eşleşmenin alanı). İtişin kendi yedeği (üstteki madde) dar kalır: anahtarın asıl kaydı varsa satır ona
/// katılır.</item>
/// </list>
/// Takma adla R'ye gelen ve anahtarı R'nin (kaldırılmış dahil) bir takma adı olan kopya Id'siyle gelen gönderimin GroupId
/// birimi yok sayılır (§11); "@" ikizi kopyasının bugünkü davranışı değişmez. Düzeltmenin sonucu (kopya + takma ad) testte
/// elle kurulur: düzeltme ucu ayrı görevdir. Kapatma anahtarı kapalıyken: takma ad bakışı ondan bağımsızdır (§9).
/// </summary>
public sealed class WpfCustomersAliasPushTests : IClassFixture<ApiFactory>
{
    private const string Platform = "instagram";
    private const string Real = "ornek_hesap";
    private const string Wrong = "ornekhesap";

    private readonly ApiFactory _factory;

    public WpfCustomersAliasPushTests(ApiFactory factory) => _factory = factory;

    private sealed record RedirectBody(Guid Id, Guid CanonicalId);
    private sealed record SyncBody(int Synced, int RetroactiveMatches, List<RedirectBody> Redirects);

    [Fact]
    public async Task Telefonu_esit_yeni_satir_R_ye_kopya_olur_ve_yonlendirilir()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var national = TestPhone.NewNational();
        var now = DateTimeOffset.UtcNow;
        var real = await SeedAsync(licenseId, Real, phone: "+90" + national, phoneChangedAt: now.AddDays(-1));
        var wrong = await SeedAsync(licenseId, Wrong, phone: "+90" + national);
        await FixAsync(tenantId, wrong, real);
        var row = Guid.NewGuid();

        // Yeni bilgisayarın formdan açtığı satır: eski yazım, aynı numara başka yazımla (eşitlik normalize edilir) ve
        // R'ninkinden eski damgalı; ad damgalı.
        var body = await PushAsync(client, licenseId, Item(row, Wrong,
            phone: "0" + national, phoneChangedAt: now.AddDays(-2), fullName: "Yeni Ad", fullNameChangedAt: now));

        body.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(row, real),
            "anahtarın asıl kaydı yok, takma ad var ve telefon R'ninkine eşit: satır R'ye katılır");
        var copy = await RowAsync(row);
        copy.MergedIntoId.Should().Be(real);
        copy.Phone.Should().BeNull("kopya satırına kişisel veri yazılmaz");
        copy.FullName.Should().BeNull();
        var stored = await RowAsync(real);
        stored.FullName.Should().Be("Yeni Ad", "veri kopya yolundan R'ye aynı birim kurallarıyla yazıldı");
        stored.Phone.Should().Be("+90" + national, "eski damgalı telefon R'ninkini ezmez");
        (await CanonicalCountAsync(licenseId, Wrong)).Should().Be(0, "yanlış yazım asıl kayıt olarak yeniden doğmadı");
    }

    [Theory]
    [InlineData("telefon-bos")]
    [InlineData("telefon-farkli")]
    [InlineData("R-nin-telefonu-bos")]
    public async Task Kanitsiz_eski_yazim_yeni_asil_kayit_acar(string scenario)
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var realPhone = scenario == "R-nin-telefonu-bos" ? null : TestPhone.NewE164();
        var pushedPhone = scenario == "telefon-bos" ? null : TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: realPhone);
        var wrong = await SeedAsync(licenseId, Wrong, phone: realPhone);
        await FixAsync(tenantId, wrong, real);
        var row = Guid.NewGuid();

        var body = await PushAsync(client, licenseId, Item(row, Wrong, phone: pushedPhone));

        body.Redirects.Should().BeEmpty("telefon kanıtı yok: takma ad uygulanmaz (S5 kural 4)");
        var created = await RowAsync(row);
        created.MergedIntoId.Should().BeNull("olağan yeni asıl kayıt açıldı");
        created.Phone.Should().Be(pushedPhone);
        (await RowAsync(real)).Phone.Should().Be(realPhone, "R'ye hiçbir şey yazılmadı");
    }

    [Fact]
    public async Task Kaldirdan_sonra_telefon_esit_olsa_da_yeni_asil_kayit()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var phone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: phone);
        var wrong = await SeedAsync(licenseId, Wrong, phone: phone);
        var alias = await FixAsync(tenantId, wrong, real);
        await RemoveAliasAsync(alias);
        var row = Guid.NewGuid();

        var body = await PushAsync(client, licenseId, Item(row, Wrong, phone: phone));

        body.Redirects.Should().BeEmpty("kaldırılmış takma ad yeni kaynağı bağlamaz (S4)");
        (await RowAsync(row)).MergedIntoId.Should().BeNull();
        (await RowAsync(wrong)).MergedIntoId.Should().Be(real, "Kaldır birleştirmeyi geri almaz");
    }

    [Fact]
    public async Task Kopya_Idsiyle_gelen_satir_takma_ada_bakmadan_R_ye_birlesir()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var real = await SeedAsync(licenseId, Real, phone: TestPhone.NewE164());
        var wrong = await SeedAsync(licenseId, Wrong, phone: TestPhone.NewE164());
        await FixAsync(tenantId, wrong, real);

        // Yönlendirmeyi henüz çekmemiş bilgisayar T'yi kendi Id'siyle, telefonsuz gönderir: takma adın telefon kuralı
        // uygulansaydı yeni asıl kayıt açılırdı. Id yolu kuraldan bağımsızdır.
        var body = await PushAsync(client, licenseId,
            Item(wrong, Wrong, fullName: "Yeni Ad", fullNameChangedAt: DateTimeOffset.UtcNow));

        body.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(wrong, real));
        (await RowAsync(real)).FullName.Should().Be("Yeni Ad", "bilinen kopyanın verisi asıl kayda yazılır");
        var copy = await RowAsync(wrong);
        copy.MergedIntoId.Should().Be(real);
        copy.FullName.Should().BeNull();
        (await CanonicalCountAsync(licenseId, Wrong)).Should().Be(0);
    }

    [Fact]
    public async Task R_S_ye_birlestiyse_satir_S_ye_gider()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var currentPhone = TestPhone.NewE164();
        var current = await SeedAsync(licenseId, "ornek.hesap", phone: currentPhone);
        var real = await SeedAsync(licenseId, Real, phone: TestPhone.NewE164());
        var wrong = await SeedAsync(licenseId, Wrong);
        await FixAsync(tenantId, wrong, real);
        // Düzeltmeden sonra R de S'ye birleşti: R kopya, telefonu boşaldı; T'nin zinciri tek adım (düzleştirildi). Takma
        // adın yazılı hedefi hâlâ R.
        await MergeAsync(real, current);
        await MergeAsync(wrong, current);
        var row = Guid.NewGuid();

        var body = await PushAsync(client, licenseId, Item(row, Wrong, phone: currentPhone));

        body.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(row, current),
            "takma ad güncel asıl kaydı (S) izler; telefon S'ninkine eşit");
        (await RowAsync(row)).MergedIntoId.Should().Be(current);
        var copy = await RowAsync(real);
        copy.MergedIntoId.Should().Be(current);
        copy.Phone.Should().BeNull("kopyaya yazılmadı");
    }

    [Fact]
    public async Task Takma_ad_ve_T_itisinde_GroupId_yok_sayilir()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var now = DateTimeOffset.UtcNow;
        var phone = TestPhone.NewE164();
        var group = $"g-{Guid.NewGuid():N}";
        var groupedAt = now.AddHours(-3);
        var real = await SeedAsync(licenseId, Real, phone: phone, phoneChangedAt: groupedAt,
            groupId: group, groupIdChangedAt: groupedAt);
        var wrong = await SeedAsync(licenseId, Wrong, phone: phone);
        var alias = await FixAsync(tenantId, wrong, real);

        // (1) Takma adla gelen yeni satır: daha yeni damgalı boş numara (form yeniden gönderildi, bağı yok).
        var row = Guid.NewGuid();
        var firstAt = now.AddHours(-2);
        var first = await PushAsync(client, licenseId, Item(row, Wrong, phone: phone, phoneChangedAt: firstAt,
            groupId: null, groupIdChangedAt: firstAt));
        first.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(row, real));
        var afterFirst = await RowAsync(real);
        afterFirst.GroupId.Should().Be(group, "takma adla gelen gönderimin GroupId birimi yok sayılır");
        afterFirst.GroupIdChangedAt.Should().Be(groupedAt);
        afterFirst.PhoneChangedAt.Should().Be(firstAt, "öbür birimler (telefon) bugünkü kuralla işlenir");

        // (2) T'nin kendi Id'siyle: daha yeni damgalı başka grup (çevrimdışı bilgisayarda T'ye yapılmış "Ayır" ya da form).
        var secondAt = now.AddHours(-1);
        var newPhone = TestPhone.NewE164();
        var second = await PushAsync(client, licenseId, Item(wrong, Wrong, phone: newPhone, phoneChangedAt: secondAt,
            groupId: $"g-{Guid.NewGuid():N}", groupIdChangedAt: secondAt));
        second.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(wrong, real));
        var afterSecond = await RowAsync(real);
        afterSecond.GroupId.Should().Be(group, "T üzerinden gelen gönderimin GroupId birimi yok sayılır");
        afterSecond.GroupIdChangedAt.Should().Be(groupedAt);
        afterSecond.Phone.Should().Be(newPhone, "telefon birimi damga kuralıyla yazıldı");

        // (3) Takma adla açılmış kopyanın (T değil) kendi Id'siyle: ölçüt kopyanın anahtarıdır, takma adın kaynağı değil.
        var thirdAt = now.AddMinutes(-30);
        await PushAsync(client, licenseId,
            Item(row, Wrong, groupId: $"g-{Guid.NewGuid():N}", groupIdChangedAt: thirdAt));
        (await RowAsync(real)).GroupId.Should().Be(group, "anahtarı takma ad olan kopyanın GroupId birimi yok sayılır");

        // (4) Kaldır'dan sonra da: kopyanın anahtarı kaldırılmış takma ad da olsa R'nin takma adıdır.
        await RemoveAliasAsync(alias);
        await PushAsync(client, licenseId,
            Item(wrong, Wrong, groupId: $"g-{Guid.NewGuid():N}", groupIdChangedAt: now.AddMinutes(-10)));
        var last = await RowAsync(real);
        last.GroupId.Should().Be(group, "kaldırılmış takma ad da sayılır");
        last.GroupIdChangedAt.Should().Be(groupedAt);
    }

    [Fact]
    public async Task At_ikizi_kopyasinin_GroupId_davranisi_degismez()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var now = DateTimeOffset.UtcNow;
        var canonical = await SeedAsync(licenseId, Real, groupId: $"g-{Guid.NewGuid():N}", groupIdChangedAt: now.AddHours(-2));
        // "@" ikizi birleşmesinin kopyası: anahtarı ("@ornek_hesap") asıl kaydınkinden farklı ama takma ad değil. Asıl kaydın
        // başka bir yazım için takma adı da var: ölçüt "asıl kaydın takma adı var mı" değil, kopyanın anahtarıdır.
        var twin = await SeedAsync(licenseId, "@" + Real);
        await MergeAsync(twin, canonical);
        var wrong = await SeedAsync(licenseId, Wrong);
        await FixAsync(tenantId, wrong, canonical);
        var pushedGroup = $"g-{Guid.NewGuid():N}";
        var pushedAt = now.AddHours(-1);

        var body = await PushAsync(client, licenseId, Item(twin, "@" + Real, groupId: pushedGroup, groupIdChangedAt: pushedAt));

        body.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(twin, canonical));
        var stored = await RowAsync(canonical);
        stored.GroupId.Should().Be(pushedGroup, "\"@\" ikizi kopyasının daha yeni damgalı numarası bugünkü gibi yazılır");
        stored.GroupIdChangedAt.Should().Be(pushedAt);
    }

    [Fact]
    public async Task Takma_adla_bekleyen_bag_yalniz_dogrulanmis_esit_telefonla_baglanir()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var phone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: phone);
        var wrong = await SeedAsync(licenseId, Wrong, phone: phone);
        await FixAsync(tenantId, wrong, real);
        // Eski yazımla kaydolmuş iki Shopper: biri R'nin telefonuyla ama henüz doğrulamamış, öbürü doğrulanmış başka
        // telefonla.
        var (sameShopper, sameLink) = await PendingLinkAsync(licenseId, Wrong, phone, verified: false);
        var (_, otherLink) = await PendingLinkAsync(licenseId, Wrong, TestPhone.NewE164(), verified: true);

        (await PushAsync(client, licenseId, Item(real, Real))).RetroactiveMatches.Should().Be(0,
            "doğrulanmamış telefon kanıt değildir, farklı telefon R'yi kanıtlamaz");
        (await LinkAsync(sameLink)).WpfCustomerId.Should().BeNull();

        await VerifyPhoneAsync(sameShopper);
        (await PushAsync(client, licenseId, Item(Guid.NewGuid(), $"u-{Guid.NewGuid():N}")))
            .RetroactiveMatches.Should().Be(0, "R bu partide yokken takma adın hedefi aday değildir");
        (await LinkAsync(sameLink)).WpfCustomerId.Should().BeNull();
        (await PushAsync(client, licenseId, Item(real, Real))).RetroactiveMatches.Should().Be(1);

        (await LinkAsync(sameLink)).WpfCustomerId.Should().Be(real, "doğrulanmış telefon R'ninkine eşit: bağ R'ye kuruldu");
        (await LinkAsync(otherLink)).WpfCustomerId.Should().BeNull("telefonu R'yi kanıtlamayan bağ beklemede kalır");
    }

    /// <summary>
    /// Eski yazımla telefonsuz bir asıl kayıt (X) varken (düzeltmeden sonra sohbetten açılmış gerçek öbür hesap; spec §9 #2,
    /// S5 kural 5): takma ad olağan eşleşmenin yedeğidir. R itilince bekleyen bağın kendi anahtarının asıl kaydı X onu
    /// kanıtlamaz; R'nin telefonu doğrulanmış telefona eşit: bağ R'ye kurulur.
    /// </summary>
    [Fact]
    public async Task Eski_yazimda_telefonsuz_asil_kayit_varken_bekleyen_bag_takma_adla_R_ye_baglanir()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var phone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: phone);
        var wrong = await SeedAsync(licenseId, Wrong, phone: phone);
        await FixAsync(tenantId, wrong, real);
        // Düzeltmeden sonra eski yazımla gerçek bir hesap da açıldı (sohbetten; telefonsuz).
        await SeedAsync(licenseId, Wrong);
        var (_, link) = await PendingLinkAsync(licenseId, Wrong, phone, verified: true);

        (await PushAsync(client, licenseId, Item(real, Real))).RetroactiveMatches.Should().Be(1,
            "olağan aday X bağı kanıtlamıyor: takma ad yedeği R'yi doğrulanmış telefonla kanıtlar");

        (await LinkAsync(link)).WpfCustomerId.Should().Be(real);
    }

    /// <summary>
    /// Bekleyen bağın anahtarının canlı asıl kaydı (X) farklı telefonlu ve bu partide yok (spec §9 #2, S5 kural 5; Görev 20:
    /// yeni bilgisayarın oynattığı farklı telefonlu form): X bağı kanıtlamaz. R itilince bağ takma ad yedeğiyle R'ye kurulur,
    /// doğrulanmış telefon R'ninkine eşit.
    /// </summary>
    [Fact]
    public async Task Bagin_anahtarinda_farkli_telefonlu_asil_kayit_varken_R_itilince_bag_R_ye_kurulur()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var phone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: phone);
        var wrong = await SeedAsync(licenseId, Wrong, phone: phone);
        await FixAsync(tenantId, wrong, real);
        await SeedAsync(licenseId, Wrong, phone: TestPhone.NewE164());
        var (_, link) = await PendingLinkAsync(licenseId, Wrong, phone, verified: true);

        (await PushAsync(client, licenseId, Item(real, Real))).RetroactiveMatches.Should().Be(1);

        (await LinkAsync(link)).WpfCustomerId.Should().Be(real, "olağan aday kanıtlanmadı, R kanıtlandı");
    }

    /// <summary>
    /// Eşitlikte olağan eşleşme kazanır (spec §9 #2, S5 kural 5): bekleyen bağın anahtarının canlı asıl kaydı (X) bu partide yok
    /// ama bağı telefonla kanıtlıyor; R de aynı telefonu taşıyor. R itilince bağ R'ye kurulmaz ve bu yol X'e de bağlamaz: bağ
    /// X'in olağan eşleşmesini bekler, X itilince ona kurulur.
    /// </summary>
    [Fact]
    public async Task Bagin_anahtarindaki_asil_kayit_bagi_kanitliyorsa_R_itilince_bag_R_ye_kurulmaz()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var phone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: phone);
        var wrong = await SeedAsync(licenseId, Wrong, phone: phone);
        await FixAsync(tenantId, wrong, real);
        var other = await SeedAsync(licenseId, Wrong, phone: phone);
        var (_, link) = await PendingLinkAsync(licenseId, Wrong, phone, verified: true);

        (await PushAsync(client, licenseId, Item(real, Real))).RetroactiveMatches.Should().Be(0,
            "bağın kendi anahtarının asıl kaydı onu kanıtlıyor: olağan eşleşmenin alanı");
        (await LinkAsync(link)).WpfCustomerId.Should().BeNull("bu yol X'e de bağlamaz");

        (await PushAsync(client, licenseId, Item(other, Wrong, phone: phone, phoneChangedAt: DateTimeOffset.UtcNow)))
            .RetroactiveMatches.Should().Be(1);
        (await LinkAsync(link)).WpfCustomerId.Should().Be(other, "olağan eşleşme: bağ eski yazımın asıl kaydına kuruldu");
    }

    /// <summary>
    /// Ne R ne bağın anahtarının asıl kaydı (X) bağı kanıtlıyor (spec §9 #2): bekleyen bağın doğrulanmış telefonu ikisininkinden
    /// de farklı. R itilince bağ beklemede kalır; takma ad yedeği de telefon kanıtı ister.
    /// </summary>
    [Fact]
    public async Task Ne_R_ne_bagin_anahtarindaki_asil_kayit_kanitlamiyorsa_bag_beklemede_kalir()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var phone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: phone);
        var wrong = await SeedAsync(licenseId, Wrong, phone: phone);
        await FixAsync(tenantId, wrong, real);
        await SeedAsync(licenseId, Wrong, phone: TestPhone.NewE164());
        var (_, link) = await PendingLinkAsync(licenseId, Wrong, TestPhone.NewE164(), verified: true);

        (await PushAsync(client, licenseId, Item(real, Real))).RetroactiveMatches.Should().Be(0);

        (await LinkAsync(link)).WpfCustomerId.Should().BeNull("telefon kanıtı yok: bağ beklemede");
    }

    /// <summary>
    /// Bağın anahtarının asıl kaydı (X, telefonsuz) R ile aynı partide itilir (spec §9 #2): olağan eşleşme X'i dener, tutmaz;
    /// takma ad yedeği aynı yanıtta bağı R'ye kurar. Sonuç X'in partide olup olmamasına bağlı değildir.
    /// </summary>
    [Fact]
    public async Task Bagin_anahtarindaki_asil_kayit_R_ile_ayni_partide_itilince_de_bag_R_ye_kurulur()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var phone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: phone);
        var wrong = await SeedAsync(licenseId, Wrong, phone: phone);
        await FixAsync(tenantId, wrong, real);
        var other = await SeedAsync(licenseId, Wrong);
        var (_, link) = await PendingLinkAsync(licenseId, Wrong, phone, verified: true);

        (await PushAsync(client, licenseId, Item(real, Real), Item(other, Wrong))).RetroactiveMatches.Should().Be(1,
            "X partide ama bağı kanıtlamıyor: takma ad yedeği R'yi kanıtlar");

        (await LinkAsync(link)).WpfCustomerId.Should().Be(real);
    }

    /// <summary>
    /// Anahtarda asıl kayıt varken itiş takma ada bakmaz (spec §9 #1, S5 kural 4): düzeltmeden sonra eski yazımla gerçek bir
    /// hesap X açıldı (sohbetten, telefonsuz). Yeni bir Id eski yazımla ve R'nin telefonuyla gelir; takma ad önce denenseydi
    /// telefon kuralı tutar, satır R'ye katılırdı. Satır X'e katılır (yönlendirme X'e), telefon X'e yazılır; R'ye hiçbir şey
    /// yazılmaz, eski yazımın asıl kaydı tek kalır.
    /// </summary>
    [Fact]
    public async Task Eski_yazimda_asil_kayit_varken_itis_takma_ada_bakmaz()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var phone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: phone);
        var wrong = await SeedAsync(licenseId, Wrong, phone: phone);
        await FixAsync(tenantId, wrong, real);
        var other = await SeedAsync(licenseId, Wrong);
        var realBefore = await RowAsync(real);
        var row = Guid.NewGuid();

        var body = await PushAsync(client, licenseId,
            Item(row, Wrong, phone: phone, phoneChangedAt: DateTimeOffset.UtcNow));

        body.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(row, other),
            "anahtarın asıl kaydı var: satır ona katılır, telefonu R'ninkine eşit olsa da takma ada bakılmaz");
        (await RowAsync(row)).MergedIntoId.Should().Be(other);
        (await RowAsync(other)).Phone.Should().Be(phone, "veri eski yazımın asıl kaydına yazıldı");
        (await RowAsync(real)).Should().BeEquivalentTo(realBefore, "R'ye hiçbir şey yazılmadı");
        (await CanonicalCountAsync(licenseId, Wrong)).Should().Be(1, "eski yazımın asıl kaydı tek: X");
    }

    /// <summary>
    /// Geriye dönük bağ yedeği yalnız etkin takma adı okur (spec §9, S5 kural 7): Kaldır'dan sonra R itilince, eski yazımla
    /// bekleyen, doğrulanmış ve R'nin telefonuyla aynı telefonlu bağ R'ye bağlanmaz.
    /// </summary>
    [Fact]
    public async Task Kaldirdan_sonra_bekleyen_bag_takma_adla_baglanmaz()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var phone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: phone);
        var wrong = await SeedAsync(licenseId, Wrong, phone: phone);
        var alias = await FixAsync(tenantId, wrong, real);
        await RemoveAliasAsync(alias);
        var (_, link) = await PendingLinkAsync(licenseId, Wrong, phone, verified: true);

        (await PushAsync(client, licenseId, Item(real, Real))).RetroactiveMatches.Should().Be(0,
            "Kaldır geriye dönük bağ eşleştirmesini de durdurur");
        (await LinkAsync(link)).WpfCustomerId.Should().BeNull();
    }

    /// <summary>
    /// Eski yazımla açılmış gerçek bir hesap KVKK ile silinmişken (spec §9 #2, S5 kural 5): silinmiş kayıt canlı değildir,
    /// bağı kanıtlayamaz. R itilince takma ad yedeği bekleyen bağı R'nin telefonuyla R'ye kurar.
    /// </summary>
    [Fact]
    public async Task Eski_yazimda_silinmis_asil_kayit_varken_bekleyen_bag_takma_adla_R_ye_baglanir()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var phone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: phone);
        var wrong = await SeedAsync(licenseId, Wrong, phone: phone);
        await FixAsync(tenantId, wrong, real);
        var purged = await SeedAsync(licenseId, Wrong);
        await WithDbAsync(async db =>
            (await db.WpfCustomerProjections.SingleAsync(p => p.Id == purged)).MarkPurged(DateTimeOffset.UtcNow));
        var (_, link) = await PendingLinkAsync(licenseId, Wrong, phone, verified: true);

        (await PushAsync(client, licenseId, Item(real, Real))).RetroactiveMatches.Should().Be(1,
            "silinmiş asıl kayıt olağan aday değildir: takma ad yedeği R'yi kanıtlar");
        (await LinkAsync(link)).WpfCustomerId.Should().Be(real);
    }

    /// <summary>
    /// En olağan yol (spec §9 #2): yönlendirmeyi henüz çekmemiş bilgisayar yalnız T'yi kendi Id'siyle iter. R bu partiye
    /// yönlendirmeyle girer ve eski yazımla bekleyen, doğrulanmış, telefonu R'yi kanıtlayan bağ aynı yanıtta R'ye kurulur.
    /// </summary>
    [Fact]
    public async Task Yalniz_T_itilince_bekleyen_bag_ayni_yanitta_R_ye_baglanir()
    {
        var (client, tenantId, licenseId) = await SetupAsync();
        var phone = TestPhone.NewE164();
        var real = await SeedAsync(licenseId, Real, phone: phone);
        var wrong = await SeedAsync(licenseId, Wrong, phone: phone);
        await FixAsync(tenantId, wrong, real);
        var (_, link) = await PendingLinkAsync(licenseId, Wrong, phone, verified: true);

        var body = await PushAsync(client, licenseId, Item(wrong, Wrong));

        body.Redirects.Should().ContainSingle().Which.Should().Be(new RedirectBody(wrong, real),
            "ön koşul: T'nin kendi Id'si R'ye yönlenir");
        body.RetroactiveMatches.Should().Be(1, "R partiye yönlendirmeyle girdi: bağ aynı yanıtta kurulur");
        (await LinkAsync(link)).WpfCustomerId.Should().Be(real);
    }

    // ── Yardımcılar ─────────────────────────────────────────────────────────────

    /// <summary>Oturum açmış yayıncı, kiracı Id'si ve lisansı. Kapatma anahtarı kapalıdır: takma ad bakışı ondan
    /// bağımsızdır (spec §9, plan Global Constraints).</summary>
    private async Task<(HttpClient Client, Guid TenantId, Guid LicenseId)> SetupAsync()
    {
        _factory.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue.Enabled
            .Should().BeFalse("takma ad yolları anahtar kapalıyken sınanır");
        var (client, tenantId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var now = DateTimeOffset.UtcNow;
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = tenantId, LicenseKey = $"alias-push-{Guid.NewGuid():N}", SkuCode = "STD",
            ActivationSlots = 1, IssuedAt = now, ExpiresAt = now.AddDays(30),
        };
        await WithDbAsync(db => db.Licenses.Add(license));
        return (client, tenantId, license.Id);
    }

    private static object Item(
        Guid id, string username, string? phone = null, DateTimeOffset? phoneChangedAt = null, string? fullName = null,
        DateTimeOffset? fullNameChangedAt = null, string? groupId = null, DateTimeOffset? groupIdChangedAt = null) => new
    {
        id, platform = Platform, username, phone, phoneChangedAt, fullName, fullNameChangedAt, groupId, groupIdChangedAt,
        updatedAt = DateTimeOffset.UtcNow, format = 2,
    };

    private static async Task<SyncBody> PushAsync(HttpClient client, Guid licenseId, params object[] items)
    {
        var resp = await client.PostAsJsonAsync($"/api/v1/licenses/{licenseId}/wpf-customers/sync",
            new { customers = items });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<SyncBody>())!;
    }

    /// <summary>"Başka bir bilgisayarın" daha önce gönderdiği asıl kayıt.</summary>
    private async Task<Guid> SeedAsync(
        Guid licenseId, string username, string? phone = null, DateTimeOffset? phoneChangedAt = null,
        string? groupId = null, DateTimeOffset? groupIdChangedAt = null)
    {
        var row = new WpfCustomerProjection
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, Platform = Platform, Username = username, Phone = phone,
            PhoneChangedAt = phoneChangedAt, GroupId = groupId, GroupIdChangedAt = groupIdChangedAt,
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1),
        };
        await WithDbAsync(db => db.WpfCustomerProjections.Add(row));
        return row.Id;
    }

    /// <summary>Düzeltmenin satırlara bıraktığı sonuç: T'nin kişisel alanları boşalır, T R'nin kopyası olur ve T'nin
    /// yazımı R'ye takma ad olur.</summary>
    private async Task<Guid> FixAsync(Guid tenantId, Guid wrong, Guid real)
    {
        var aliasId = Guid.NewGuid();
        await WithDbAsync(async db =>
        {
            var row = await db.WpfCustomerProjections.SingleAsync(p => p.Id == wrong);
            row.ScrubPersonal();
            row.MergedIntoId = real;
            db.CustomerUsernameAliases.Add(new CustomerUsernameAlias
            {
                Id = aliasId, LicenseId = row.LicenseId, Platform = row.Platform, Username = row.Username,
                SourceCustomerId = wrong, TargetCustomerId = real, CreatedAt = DateTimeOffset.UtcNow,
                CreatedByCustomerId = tenantId,
            });
        });
        return aliasId;
    }

    /// <summary>Birleştirme işi gibi: <paramref name="copy"/>'nin kişisel alanları boşalır, satır <paramref name="into"/>'nun
    /// kopyası olur.</summary>
    private Task MergeAsync(Guid copy, Guid into) => WithDbAsync(async db =>
    {
        var row = await db.WpfCustomerProjections.IgnoreQueryFilters().SingleAsync(p => p.Id == copy);
        row.ScrubPersonal();
        row.MergedIntoId = into;
    });

    private Task RemoveAliasAsync(Guid aliasId) => WithDbAsync(async db =>
        (await db.CustomerUsernameAliases.SingleAsync(a => a.Id == aliasId)).RemovedAt = DateTimeOffset.UtcNow);

    /// <summary>Eski yazımla kaydolmuş Shopper'ın bekleyen bağı.</summary>
    private async Task<(Guid ShopperId, Guid LinkId)> PendingLinkAsync(
        Guid licenseId, string username, string phone, bool verified)
    {
        var now = DateTimeOffset.UtcNow;
        // Tam ad: testlerde OrderDeck.LicenseServer.Tests.Controllers.Shopper ad alanı da var.
        var shopper = new OrderDeck.LicenseServer.Domain.Shopper
        {
            Id = Guid.NewGuid(), FullName = "Ornek Shopper", Phone = phone, PhoneVerifiedAt = verified ? now : null,
            PasswordHash = $"hash-{Guid.NewGuid():N}", Address = "Adres", CreatedAt = now, UpdatedAt = now,
        };
        var link = new ShopperBroadcasterLink
        {
            Id = Guid.NewGuid(), ShopperId = shopper.Id, LicenseId = licenseId, Platform = Platform, Username = username,
            JoinedAt = now,
        };
        await WithDbAsync(db =>
        {
            db.Shoppers.Add(shopper);
            db.ShopperBroadcasterLinks.Add(link);
        });
        return (shopper.Id, link.Id);
    }

    private Task VerifyPhoneAsync(Guid shopperId) => WithDbAsync(async db =>
        (await db.Shoppers.SingleAsync(s => s.Id == shopperId)).PhoneVerifiedAt = DateTimeOffset.UtcNow);

    private async Task<ShopperBroadcasterLink> LinkAsync(Guid linkId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().ShopperBroadcasterLinks.AsNoTracking()
            .SingleAsync(l => l.Id == linkId);
    }

    private async Task<WpfCustomerProjection> RowAsync(Guid id)
    {
        using var scope = _factory.Services.CreateScope();
        // Kopyalar varsayılan sorgulardan gizli (A5b) — burada açıkça istenir.
        return await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().WpfCustomerProjections
            .IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == id);
    }

    /// <summary>Lisansta bu yazımın asıl kayıt sayısı.</summary>
    private async Task<int> CanonicalCountAsync(Guid licenseId, string username)
    {
        using var scope = _factory.Services.CreateScope();
        var key = WpfCustomerProjection.IdentityKeyOf(username);
        return await scope.ServiceProvider.GetRequiredService<LicenseDbContext>().WpfCustomerProjections
            .CountAsync(p => p.LicenseId == licenseId && p.Platform == Platform && p.IdentityKey == key);
    }

    private Task WithDbAsync(Action<LicenseDbContext> write) => WithDbAsync(db =>
    {
        write(db);
        return Task.CompletedTask;
    });

    private async Task WithDbAsync(Func<LicenseDbContext, Task> write)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        await write(db);
        await db.SaveChangesAsync();
    }
}
