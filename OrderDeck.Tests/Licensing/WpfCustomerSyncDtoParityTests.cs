using FluentAssertions;
using OrderDeck.Licensing.Api.Models;
using ServerPullController = OrderDeck.LicenseServer.Controllers.Licenses.LicensesWpfCustomersPullController;
using ServerSyncController = OrderDeck.LicenseServer.Controllers.Licenses.LicensesWpfCustomersSyncController;

namespace OrderDeck.Tests.Licensing;

/// <summary>
/// Müşteri senkronunun iki kaydı iki tarafta aynı alanları aynı tiple taşır (spec 2026-12-23 §9): itişte sunucunun
/// <see cref="ServerSyncController.SyncItem"/>'ı ile <see cref="WpfCustomerSyncItem"/>, akışta sunucunun
/// <see cref="ServerPullController.WpfCustomerChangeItem"/>'ı ile <see cref="WpfCustomerChangeItem"/>. Tel JSON'dur ve alanlar
/// adla eşlenir: biri eklenir ya da adı değişirse öbürü de değişmeli, yoksa karşı taraf alanı sessizce atar (fatura bloğu
/// böyle kaybolurdu). Tip de bağlar: sunucu fatura bloğunun iki bayrağını bloksuz ya da kaldırılmış satırda, çözülemeyen
/// blokta ve yönlendirmede null gönderir; istemcide bayrak <c>bool</c>'a dönseydi System.Text.Json null değerde atar, o satırı
/// taşıyan her akış sayfası düşer ve çekiş takılırdı. Başvuru tiplerinin null işareti (<c>string</c>/<c>string?</c>) çalışma anında
/// aynı tiptir, karşılaştırmaya girmez. Sıra bağlamaz: sunucunun akış kaydında fatura alanları <c>ChangeSeq</c>'ten önce ve
/// varsayılansızdır (derleyici eşlemeyi zorlar), istemcinin kayıtlarında sona eklenmiş ve varsayılanlıdır. Tel adları
/// camelCase'dir: ad karşılaştırması büyük/küçük harf duyarsız.
/// </summary>
public sealed class WpfCustomerSyncDtoParityTests
{
    [Fact]
    public void Itis_kaydi_sunucunun_SyncItem_alanlariyla_ayni()
        => ParametersOf(typeof(WpfCustomerSyncItem)).Should().BeEquivalentTo(
            ParametersOf(typeof(ServerSyncController.SyncItem)),
            "itiş kaydı sunucunun okuduğu alanları aynı ad ve tiple taşır");

    [Fact]
    public void Akis_kaydi_sunucunun_WpfCustomerChangeItem_alanlariyla_ayni()
        => ParametersOf(typeof(WpfCustomerChangeItem)).Should().BeEquivalentTo(
            ParametersOf(typeof(ServerPullController.WpfCustomerChangeItem)),
            "akış kaydı sunucunun yazdığı alanları aynı ad ve tiple okur");

    /// <summary>Kaydın kurucu parametreleri: küçük harfli ad (büyük/küçük harf duyarsız) → tip adı. Sözlük: eksik ad da
    /// farklı tip de hata iletisinde adıyla görünür.</summary>
    private static Dictionary<string, string> ParametersOf(Type record)
        => record.GetConstructors().Single().GetParameters()
            .ToDictionary(p => p.Name!.ToLowerInvariant(), p => p.ParameterType.ToString());
}
