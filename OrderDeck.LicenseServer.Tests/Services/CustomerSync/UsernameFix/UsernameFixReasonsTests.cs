using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmenin ön koşulları (spec 2026-12-22 §6, §8; plan Görev 4 dilim A), <see cref="UsernameFixSubjectReader"/>
/// doğrudan. Temel çift uygundur: formdan gelen telefonlu T ("ornekhesap…") ve sohbetten gelen telefonsuz R
/// ("ornek_hesap…"), ikisi de grupsuz, aynı platformda; her senaryo yalnız kendi koşulunu ekler. Açık istek beklenti
/// okuyucusunun tanımıdır (<see cref="UsernameFixOpenRequests"/>, Görev 3): kalanı olan, siparişi kargoya bağlanmamış, süresi
/// geçmemiş istek. Telefon kuralı <see cref="UsernameFixPhoneRuleTests"/>'te. InMemory: kilitli okumanın ve sorguların SQL
/// karşılığı önizlemenin ilişkisel testinde ve uygulama ucunda (Görev 4 dilim B, Görev 7).
/// </summary>
public sealed class UsernameFixReasonsTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public UsernameFixReasonsTests(ApiFactory factory) => _factory = factory;

    [Theory]
    [InlineData("same-account")]
    [InlineData("different-platform")]
    [InlineData("real-not-canonical")]
    [InlineData("wrong-purged")]
    [InlineData("real-purged")]
    [InlineData("wrong-shopper-created")]
    [InlineData("real-shopper-created")]
    [InlineData("alias-exists")]
    [InlineData("open-payment-request")]
    [InlineData("person-key-change-open-request")]
    public async Task Her_ret_kodu_tek_basina_doner(string code)
    {
        var kit = await UsernameFixTestKit.CreateAsync(_factory);
        var (wrong, real) = await ScenarioAsync(kit, code);

        (await kit.ReasonsAsync(wrong, real)).Should().Equal(new[] { code }, "senaryo yalnız {0} koşulunu taşır", code);
    }

    /// <summary>
    /// Bir yazım aynı anahtarda ikinci kez bağlanamaz (spec §6 <c>alias-exists</c>, §18): eski düzeltmenin takma adı etkinken T
    /// reddedilir; o hesabın kartından Kaldır'lanınca aynı düzeltme uygun olur.
    /// </summary>
    [Fact]
    public async Task Kaldirilmis_takma_ad_engellemez()
    {
        var kit = await UsernameFixTestKit.CreateAsync(_factory);
        var (wrongName, realName) = UsernameFixTestKit.NewSpellings();
        var alias = await EarlierFixAsync(kit, wrongName);
        var wrong = await kit.RowAsync(wrongName, UsernameFixTestKit.NewPhone());
        var real = await kit.RowAsync(realName);
        (await kit.ReasonsAsync(wrong, real)).Should().Equal(new[] { "alias-exists" }, "ön koşul: etkin takma ad engeller");

        await kit.RemoveAliasAsync(alias.Id);

        (await kit.ReasonsAsync(wrong, real)).Should().BeEmpty("Kaldır'lanmış takma ad aynı yazımın yeniden bağlanmasını engellemez");
    }

    /// <summary>
    /// Ödeme isteği ve banka kararı (spec §6 Q4): aynı gruptaki çiftte T'nin açık isteği izinlidir (kişi anahtarı <c>g:G</c>
    /// birleştirmeden sonra da aynıdır). Kapanmış istek yalnız geçmiştir; banka kararı kopyayı çözen okuyuculardan okunur: ikisi
    /// de grupsuz çiftte de izinlidir.
    /// </summary>
    [Fact]
    public async Task Acik_istek_ayni_grupta_izinli_kapanmis_istek_ve_banka_karari_hep_izinli()
    {
        var kit = await UsernameFixTestKit.CreateAsync(_factory);
        var group = NewGroup();
        var (wrongName, realName) = UsernameFixTestKit.NewSpellings();
        var groupedWrong = await kit.RowAsync(wrongName, UsernameFixTestKit.NewPhone(), group);
        var groupedReal = await kit.RowAsync(realName, group: group);
        await kit.OpenRequestAsync(groupedWrong);
        await kit.BankDecisionAsync(groupedWrong);

        (await kit.ReasonsAsync(groupedWrong, groupedReal)).Should().BeEmpty("aynı grupta açık istek bölünmez");

        var (loneWrongName, loneRealName) = UsernameFixTestKit.NewSpellings();
        var loneWrong = await kit.RowAsync(loneWrongName, UsernameFixTestKit.NewPhone());
        var loneReal = await kit.RowAsync(loneRealName);
        await kit.ClosedRequestAsync(loneWrong);
        await kit.BankDecisionAsync(loneWrong);

        (await kit.ReasonsAsync(loneWrong, loneReal)).Should().BeEmpty(
            "kapanmış istek ve banka kararı grup ne olursa olsun izinli");
    }

    /// <summary>
    /// Grup kuralının 2. durumu (spec §8): R grupsuz, T'nin grubunda canlı bir X var, hedef T'nin grubu. Açık istek yalnız X'teyse
    /// uygundur: X'in kişi anahtarı değişmez, istek T'nin satırında değildir. R'nin kendi açık isteği varsa ret: R gruba girer,
    /// kişi anahtarı <c>c:R</c>'den <c>g:G</c>'ye geçer ve istek bölünürdü.
    /// </summary>
    [Fact]
    public async Task Durum2_de_acik_istek_yalniz_X_teyse_uygundur()
    {
        var kit = await UsernameFixTestKit.CreateAsync(_factory);
        var group = NewGroup();
        var (wrongName, realName) = UsernameFixTestKit.NewSpellings();
        var wrong = await kit.RowAsync(wrongName, UsernameFixTestKit.NewPhone(), group);
        var other = await kit.RowAsync(group: group, platform: "youtube");
        var real = await kit.RowAsync(realName);
        await kit.OpenRequestAsync(other);

        (await kit.ReasonsAsync(wrong, real)).Should().BeEmpty("istek yalnız X'te: kimsenin kişi anahtarı bölünmez");

        await kit.OpenRequestAsync(real);

        (await kit.ReasonsAsync(wrong, real)).Should().Equal(new[] { "person-key-change-open-request" },
            "R'nin açık isteği varken R'nin kişi anahtarı değişir");
    }

    /// <summary>
    /// Bulunan bütün kodlar spec §6 tablosunun sırasıyla döner (önizleme ve 409 <c>not-eligible</c> aynı listeyi taşır). R'nin
    /// telefonu bilerek bırakıldı: kopyada boşaltılmış olurdu.
    /// </summary>
    [Fact]
    public async Task Bulunan_butun_kodlar_tablo_sirasiyla_doner()
    {
        var kit = await UsernameFixTestKit.CreateAsync(_factory);
        var (wrongName, realName) = UsernameFixTestKit.NewSpellings();
        await EarlierFixAsync(kit, wrongName);
        var phone = UsernameFixTestKit.NewPhone();
        var wrong = await kit.RowAsync(wrongName, phone, shape: r => r.CreatedByShopper = true);
        var current = await kit.RowAsync(platform: "youtube");
        var real = await kit.RowAsync(realName, UsernameFixTestKit.NewPhone(phone), platform: "youtube",
            shape: r => r.MergedIntoId = current.Id);
        await kit.OpenRequestAsync(wrong);

        (await kit.ReasonsAsync(wrong, real)).Should().Equal(
            "different-platform", "real-not-canonical", "wrong-shopper-created", "phones-differ", "alias-exists",
            "open-payment-request");
    }

    /// <summary>
    /// Öznenin ham okuması (spec §6): iki satır da kiracının aynı lisansındaysa kurulur. Kişiler satırın kendisi ve grubunun
    /// canlı asıl üyeleridir: silinmiş üye ve kopya girmez. Başka kiracının ya da bilinmeyen Id bulunmaz (ikisi ayırt edilmez);
    /// aynı kiracının öbür lisansı ayrı cevaptır. Hedefsiz okuma (<see cref="UsernameFixSubjectReader.ReadWrongAsync"/>) aynı
    /// kuraldır. Kilitsiz okuma izlemez; kilit altındaki okuma yazılacak satırları izler.
    /// </summary>
    [Fact]
    public async Task Ozne_kiracinin_ayni_lisanstaki_iki_satirindan_kurulur_kisiler_canli_asil_uyelerdir()
    {
        var kit = await UsernameFixTestKit.CreateAsync(_factory);
        var group = NewGroup();
        var (wrongName, realName) = UsernameFixTestKit.NewSpellings();
        var wrong = await kit.RowAsync(wrongName, UsernameFixTestKit.NewPhone(), group);
        var other = await kit.RowAsync(group: group, platform: "youtube");
        await kit.RowAsync(group: group, platform: "tiktok", shape: r => r.MarkPurged(DateTimeOffset.UtcNow));
        await kit.RowAsync(group: group, shape: r => r.MergedIntoId = other.Id);
        var real = await kit.RowAsync(realName);

        var subject = (await kit.ReadAsync(wrong.Id, real.Id)).Should().BeOfType<UsernameFixSubjectResult.Found>()
            .Which.Subject;
        (subject.LicenseId, subject.Wrong.Id, subject.Real.Id).Should().Be((kit.LicenseId, wrong.Id, real.Id));
        subject.WrongPerson.Select(p => p.Id).Should().BeEquivalentTo(new[] { wrong.Id, other.Id },
            "silinmiş üye ve kopya kişiye girmez");
        subject.RealPerson.Select(p => p.Id).Should().Equal(real.Id);

        var stranger = await UsernameFixTestKit.CreateAsync(_factory);
        var foreign = await stranger.RowAsync(realName);
        (await kit.ReadAsync(wrong.Id, real.Id, stranger.TenantId)).Should().BeOfType<UsernameFixSubjectResult.NotFound>();
        (await kit.ReadAsync(wrong.Id, foreign.Id)).Should().BeOfType<UsernameFixSubjectResult.NotFound>();
        (await kit.ReadAsync(wrong.Id, Guid.NewGuid())).Should().BeOfType<UsernameFixSubjectResult.NotFound>();
        var elsewhere = await (await kit.SecondLicenseAsync()).RowAsync(realName);
        (await kit.ReadAsync(wrong.Id, elsewhere.Id)).Should().BeOfType<UsernameFixSubjectResult.DifferentLicense>();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var reader = scope.ServiceProvider.GetRequiredService<UsernameFixSubjectReader>();
        var alone = await reader.ReadWrongAsync(kit.TenantId, wrong.Id, CancellationToken.None);
        alone.Should().NotBeNull();
        (alone!.LicenseId, alone.Wrong.Id).Should().Be((kit.LicenseId, wrong.Id));
        alone.Person.Select(p => p.Id).Should().BeEquivalentTo(new[] { wrong.Id, other.Id });
        db.Entry(alone.Wrong).State.Should().Be(EntityState.Detached, "kilitsiz okuma izlemez");
        (await reader.ReadWrongAsync(stranger.TenantId, wrong.Id, CancellationToken.None)).Should().BeNull();

        var held = (await reader.ReadAsync(kit.TenantId, wrong.Id, real.Id, hold: true, CancellationToken.None))
            .Should().BeOfType<UsernameFixSubjectResult.Found>().Which.Subject;
        held.WrongPerson.Concat(held.RealPerson).Should().OnlyContain(p => db.Entry(p).State == EntityState.Unchanged,
            "kilit altındaki okuma yazılacak satırları izler");
    }

    // ── Senaryolar ────────────────────────────────────────────────────────────

    private static string NewGroup() => $"g-{Guid.NewGuid():N}";

    /// <summary>T'nin yazımıyla daha önce yapılmış bir düzeltme: o satır başka bir R'ye kopya oldu, takma adı etkin. T,
    /// eski yazımla sonradan açılmış başka bir asıl kayıttır (S5 kural 1).</summary>
    private static async Task<CustomerUsernameAlias> EarlierFixAsync(UsernameFixTestKit kit, string wrongName)
    {
        var earlierReal = await kit.RowAsync();
        var earlierWrong = await kit.RowAsync(wrongName, shape: r => r.MergedIntoId = earlierReal.Id);
        return await kit.AliasAsync(earlierWrong, earlierReal.Id);
    }

    /// <summary>Temel uygun çifte yalnız <paramref name="code"/>'un koşulunu ekler.</summary>
    private static async Task<(WpfCustomerProjection Wrong, WpfCustomerProjection Real)> ScenarioAsync(
        UsernameFixTestKit kit, string code)
    {
        var (wrongName, realName) = UsernameFixTestKit.NewSpellings();
        var now = DateTimeOffset.UtcNow;
        Task<WpfCustomerProjection> Wrong(Action<WpfCustomerProjection>? shape = null) =>
            kit.RowAsync(wrongName, UsernameFixTestKit.NewPhone(), shape: shape);
        Task<WpfCustomerProjection> Real(Action<WpfCustomerProjection>? shape = null) => kit.RowAsync(realName, shape: shape);

        switch (code)
        {
            case "same-account":
            {
                // Satır geçici ve silinmiş: kod tek başına dönmeseydi dört kod daha dönerdi.
                var row = await Wrong(r =>
                {
                    r.CreatedByShopper = true;
                    r.MarkPurged(now);
                });
                return (row, row);
            }
            case "different-platform":
                return (await Wrong(), await kit.RowAsync(realName, platform: "youtube"));
            case "real-not-canonical":
            {
                var current = await kit.RowAsync();
                return (await Wrong(), await Real(r => r.MergedIntoId = current.Id));
            }
            case "wrong-purged":
                return (await Wrong(r => r.MarkPurged(now)), await Real());
            case "real-purged":
                return (await Wrong(), await Real(r => r.MarkPurged(now)));
            case "wrong-shopper-created":
                return (await Wrong(r => r.CreatedByShopper = true), await Real());
            case "real-shopper-created":
                return (await Wrong(), await Real(r => r.CreatedByShopper = true));
            case "alias-exists":
                await EarlierFixAsync(kit, wrongName);
                return (await Wrong(), await Real());
            case "open-payment-request":
            {
                var wrong = await Wrong();
                await kit.OpenRequestAsync(wrong);
                return (wrong, await Real());
            }
            case "person-key-change-open-request":
            {
                // 1. durum: hedef R'nin grubu; T'nin grubundaki X hedefe taşınır ve X'in kişisinde (T'nin grubu) açık istek
                // var. İstek T'nin satırında değil: open-payment-request dönmez.
                var wrongGroup = NewGroup();
                var wrong = await kit.RowAsync(wrongName, UsernameFixTestKit.NewPhone(), wrongGroup);
                var other = await kit.RowAsync(group: wrongGroup, platform: "youtube");
                await kit.OpenRequestAsync(other);
                return (wrong, await kit.RowAsync(realName, group: NewGroup()));
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(code), code, "bilinmeyen senaryo");
        }
    }
}
