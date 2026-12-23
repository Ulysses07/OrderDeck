using FluentAssertions;
using OrderDeck.Licensing.Api.Models;
using ServerPullController = OrderDeck.LicenseServer.Controllers.Licenses.LicensesWpfCustomersPullController;
using ServerSyncController = OrderDeck.LicenseServer.Controllers.Licenses.LicensesWpfCustomersSyncController;

namespace OrderDeck.Tests.Licensing;

/// <summary>
/// Müşteri senkronunun iki kaydı iki tarafta aynı alanları taşır (spec 2026-12-23 §9): itişte sunucunun
/// <see cref="ServerSyncController.SyncItem"/>'ı ile <see cref="WpfCustomerSyncItem"/>, akışta sunucunun
/// <see cref="ServerPullController.WpfCustomerChangeItem"/>'ı ile <see cref="WpfCustomerChangeItem"/>. Tel JSON'dur ve alanlar
/// adla eşlenir: biri eklenir ya da adı değişirse öbürü de değişmeli, yoksa karşı taraf alanı sessizce atar (fatura bloğu
/// böyle kaybolurdu). Sıra bağlamaz: sunucunun akış kaydında fatura alanları <c>ChangeSeq</c>'ten önce ve varsayılansızdır
/// (derleyici eşlemeyi zorlar), istemcinin kayıtlarında sona eklenmiş ve varsayılanlıdır. Tel adları camelCase'dir:
/// karşılaştırma büyük/küçük harf duyarsız.
/// </summary>
public sealed class WpfCustomerSyncDtoParityTests
{
    [Fact]
    public void Itis_kaydi_sunucunun_SyncItem_alanlariyla_ayni()
        => NamesOf(typeof(WpfCustomerSyncItem)).Should().BeEquivalentTo(
            NamesOf(typeof(ServerSyncController.SyncItem)), "itiş kaydı sunucunun okuduğu alanları aynı adla taşır");

    [Fact]
    public void Akis_kaydi_sunucunun_WpfCustomerChangeItem_alanlariyla_ayni()
        => NamesOf(typeof(WpfCustomerChangeItem)).Should().BeEquivalentTo(
            NamesOf(typeof(ServerPullController.WpfCustomerChangeItem)), "akış kaydı sunucunun yazdığı alanları aynı adla okur");

    /// <summary>Kaydın kurucu parametre adları, küçük harfle (büyük/küçük harf duyarsız küme).</summary>
    private static IEnumerable<string> NamesOf(Type record)
        => record.GetConstructors().Single().GetParameters().Select(p => p.Name!.ToLowerInvariant());
}
