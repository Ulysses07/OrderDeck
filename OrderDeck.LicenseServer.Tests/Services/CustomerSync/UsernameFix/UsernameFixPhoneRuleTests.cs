using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Telefon kuralı (spec 2026-12-22 S3, §6, §18 "S3 kişi düzeyi"; plan Görev 4 dilim A). Satır kuralı bağlayıcıdır: T'nin ve
/// R'nin telefonu dolu ve normalize edilince farklıysa ret. Kişi kuralı yalnız ret ekler: iki kişinin (grup, grupsuzsa satır)
/// canlı asıl üyelerinden toplanan normalize telefon kümeleri ikisi de dolu ve ayrıksa ret. Silinmiş üyenin ve kopyanın
/// telefonu sayılmaz; bu iki senaryoda telefon bilerek bırakıldı (gerçekte boşaltılmış olurdu). Operatöre telefon seçtirilmez:
/// önizlemede yalnız <c>phones-differ</c> döner ya da hiçbir şey. Eşitlik <see cref="UsernameFixPhone.Same"/>'dir; aynı numara
/// bir senaryoda başka yazımla girer. InMemory.
/// </summary>
public sealed class UsernameFixPhoneRuleTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    public UsernameFixPhoneRuleTests(ApiFactory factory) => _factory = factory;

    [Theory]
    [InlineData("a", true)]
    [InlineData("b", true)]
    [InlineData("c", false)]
    [InlineData("c2", true)]
    [InlineData("d", true)]
    [InlineData("e", false)]
    [InlineData("f", false)]
    [InlineData("silinmis-uye", false)]
    [InlineData("kopya", false)]
    [InlineData("b-ayna", true)]
    [InlineData("c-ayna", false)]
    public async Task Telefon_kurali(string scenario, bool rejected)
    {
        var kit = await UsernameFixTestKit.CreateAsync(_factory);
        var (wrong, real) = await ScenarioAsync(kit, scenario);

        (await kit.ReasonsAsync(wrong, real)).Should().Equal(
            rejected ? new[] { "phones-differ" } : Array.Empty<string>(), "senaryo ({0})", scenario);
    }

    private static async Task<(WpfCustomerProjection Wrong, WpfCustomerProjection Real)> ScenarioAsync(
        UsernameFixTestKit kit, string scenario)
    {
        var (wrongName, realName) = UsernameFixTestKit.NewSpellings();
        var group = $"g-{Guid.NewGuid():N}";
        var phone = UsernameFixTestKit.NewPhone();
        var other = UsernameFixTestKit.NewPhone(phone);
        var third = UsernameFixTestKit.NewPhone(phone, other);

        switch (scenario)
        {
            case "a":
                // İki grupsuz satır, telefonlar farklı: satır kuralı.
                return (await kit.RowAsync(wrongName, phone), await kit.RowAsync(realName, other));
            case "b":
            {
                // R telefonsuz ama R'nin grubunda farklı telefonlu üye var, T telefonlu: kümeler ayrık.
                var real = await kit.RowAsync(realName, group: group);
                await kit.RowAsync(phone: other, group: group, platform: "youtube");
                return (await kit.RowAsync(wrongName, phone), real);
            }
            case "c":
            {
                // (b) + grupta T'ninkiyle aynı telefonlu bir üye (ulusal yazımla): kümeler ortak telefon paylaşır. R satırı
                // telefonsuz, T'nin telefonu R'ye geçer; seçim istenmez.
                var real = await kit.RowAsync(realName, group: group);
                await kit.RowAsync(phone: other, group: group, platform: "youtube");
                await kit.RowAsync(phone: "0" + phone[3..], group: group, platform: "tiktok");
                return (await kit.RowAsync(wrongName, phone), real);
            }
            case "c2":
            {
                // İki satır dolu ve farklı; R'nin grubunda T'ninkiyle aynı telefonlu üye var, kümeler ortak: satır kuralı
                // bağlayıcıdır, yine ret.
                var real = await kit.RowAsync(realName, other, group);
                await kit.RowAsync(phone: phone, group: group, platform: "youtube");
                return (await kit.RowAsync(wrongName, phone), real);
            }
            case "d":
                // T ile R aynı grupta, iki satır dolu ve farklı.
                return (await kit.RowAsync(wrongName, phone, group), await kit.RowAsync(realName, other, group));
            case "e":
            {
                // Aynı grupta biri boş: iki kişi aynı kümedir, grupta üçüncü bir telefon olsa da kişi kuralı ret eklemez.
                var wrong = await kit.RowAsync(wrongName, phone, group);
                await kit.RowAsync(phone: third, group: group, platform: "youtube");
                return (wrong, await kit.RowAsync(realName, group: group));
            }
            case "f":
            {
                // T'nin kümesi boş (telefonsuz, grupsuz), R'nin kişisinde telefon var.
                var real = await kit.RowAsync(realName, group: group);
                await kit.RowAsync(phone: other, group: group, platform: "youtube");
                return (await kit.RowAsync(wrongName), real);
            }
            case "silinmis-uye":
            {
                // (b), ama farklı telefonlu üye KVKK ile silinmiş: sayılmaz, R'nin kümesi boş kalır.
                var real = await kit.RowAsync(realName, group: group);
                await kit.RowAsync(phone: other, group: group, platform: "youtube",
                    shape: r => r.PurgedAt = DateTimeOffset.UtcNow);
                return (await kit.RowAsync(wrongName, phone), real);
            }
            case "kopya":
            {
                // (b), ama farklı telefonlu satır R'nin eski bir kopyası: kişiye girmez.
                var real = await kit.RowAsync(realName, group: group);
                await kit.RowAsync(phone: other, group: group, shape: r => r.MergedIntoId = real.Id);
                return (await kit.RowAsync(wrongName, phone), real);
            }
            case "b-ayna":
            {
                // (b)'nin aynası, kişi kuralı simetrik: T telefonsuz ama T'nin grubunda farklı telefonlu üye var, R grupsuz ve
                // telefonlu. Satır kuralı tutmaz (T boş); kümeler ayrık.
                var wrong = await kit.RowAsync(wrongName, group: group);
                await kit.RowAsync(phone: other, group: group, platform: "youtube");
                return (wrong, await kit.RowAsync(realName, phone));
            }
            case "c-ayna":
            {
                // (b-ayna) + T'nin grubunda R'nin telefonunu (ulusal yazımla) taşıyan ikinci bir üye: kümeler ortak telefon
                // paylaşır, ret yok.
                var wrong = await kit.RowAsync(wrongName, group: group);
                await kit.RowAsync(phone: other, group: group, platform: "youtube");
                await kit.RowAsync(phone: "0" + phone[3..], group: group, platform: "tiktok");
                return (wrong, await kit.RowAsync(realName, phone));
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "bilinmeyen senaryo");
        }
    }
}
